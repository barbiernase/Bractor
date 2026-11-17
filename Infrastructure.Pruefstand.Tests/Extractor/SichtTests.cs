using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using GraphExtractor;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Infrastructure.Pruefstand.Extractor;

/// <summary>
/// Werkbank P7.3: Ableitungen nur auf dem Server. Die Sonden-Domäne „Leihwesen“ wird wie in der Werkbank gelesen (Extraktion → Board); die
/// Sicht (<c>board.sicht</c>, <see cref="Sicht"/>) trägt Domäne, Block, Kanten, Einklappen, Inseln, die statische Kette und das Urteil für ⊕.
/// Geprüft wird an Code-Fakten der Sonde — nie an Namen geraten: eine Projektion im Namespace <c>Leihwesen.Lesen</c> steht in der Domäne
/// des Aggregats, dessen Events sie liest.
/// </summary>
public class SichtTests
{
    private static async Task<JsonObject> BoardAsync()
    {
        _ = typeof(Abstractions.IEvent); _ = typeof(Core.MartenStore); _ = typeof(Marten.IDocumentStore);
        var refs = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToImmutableArray();
        using var ws = new AdhocWorkspace();
        var projekt = ws.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Leihwesen", "Leihwesen", LanguageNames.CSharp,
            filePath: "/sonde/Leihwesen.csproj", metadataReferences: refs,
            compilationOptions: new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
        foreach (var (name, text) in Sonde.Alle().Append(("GlobalUsings.cs",
                     "global using System;\nglobal using System.Collections.Generic;\nglobal using System.Linq;\nglobal using System.Threading;\nglobal using System.Threading.Tasks;\n")))
            ws.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(projekt.Id), name,
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(text), VersionStamp.Create())), filePath: "/sonde/" + name));
        var loesung = ws.CurrentSolution;
        var comp = (await loesung.Projects.Single().GetCompilationAsync())!;
        var dom = new DomainExtractor([comp], new HashSet<string> { "Leihwesen" }, new Quelltexte(loesung)).Extract();
        dom.Wurzel = "/sonde";
        return ModellMapper.ZuBoard(new GraphBuilder(RoutingTruth.AusDecideSignaturen([comp]), dom).Build(), dom, new CompositionRoot());
    }

    private static string Id(JsonObject board, string sammlung, string feld, string wert) =>
        (string)(board[sammlung] as JsonArray)!.OfType<JsonObject>().First(x => (string?)x[feld] == wert)["_id"]!;
    private static JsonObject Karte(JsonObject board, string id) => (JsonObject)board["sicht"]!["karten"]![id]!;

    [Fact]
    public async Task Das_Board_traegt_die_Sicht_Karten_und_Kanten()
    {
        var board = await BoardAsync();
        var s = board["sicht"]!.AsObject();
        var dec = "dec:" + Id(board, "decider", "command", "LeiheAus");
        s["karten"]!.AsObject().ContainsKey(dec).Should().BeTrue();
        var kanten = s["kanten"]!.AsArray().Select(k => (string)k![0]! + "→" + (string)k[1]!).ToList();
        kanten.Should().Contain(["rec:LeiheAus→" + dec, dec + "→rec:Ausgeliehen", dec + "→agg:Leihvorgang"]);
        // Eine Funktion ist eine Karte zwischen Eingang und Ausgaben (nur aus der Signatur ihres Auf).
        var fb = "fb:" + Id(board, "bausteinFunktionen", "name", "SchadenBeiRueckgabe");
        s["karten"]!.AsObject().ContainsKey(fb).Should().BeTrue();
        kanten.Should().Contain(["rec:Rueckgabe→" + fb, fb + "→rec:Schaden"]);
    }

    [Fact]
    public async Task Domaene_und_Block_folgen_dem_Graphen_nicht_dem_Namespace()
    {
        var board = await BoardAsync();
        Karte(board, "rec:Ausgeliehen")["block"]!.GetValue<string>().Should().Be("Leihvorgang");
        Karte(board, "rec:Ausgeliehen")["domaene"]!.GetValue<string>().Should().Be("Leihwesen.Ausleihe");
        Karte(board, "rec:Ausgeliehen")["aggregat"]!.GetValue<string>().Should().Be("Leihvorgang");
        // Projektion, Reader, Store und ReadModel stehen in Leihwesen.Lesen — gehören aber zum Leihvorgang (sie lesen seine Events).
        var prj = "prj:" + Id(board, "projektionen", "name", "Leihliste");
        Karte(board, prj)["domaene"]!.GetValue<string>().Should().Be("Leihwesen.Ausleihe");
        Karte(board, prj)["storeScope"]!.AsArray().Select(x => (string)x!).Should().Equal("ILeihBuch");
        Karte(board, "rdr:" + Id(board, "reader", "name", "LeihAuskunftLeser"))["block"]!.GetValue<string>().Should().Be("Leihvorgang");
        Karte(board, "sto:" + Id(board, "stores", "name", "ILeihBuch"))["domaene"]!.GetValue<string>().Should().Be("Leihwesen.Ausleihe");
        // Wert-Typ: die Signatur steckt nur in Records des Leihvorgangs → dort.
        Karte(board, "rec:Signatur")["domaene"]!.GetValue<string>().Should().Be("Leihwesen.Ausleihe");
    }

    [Fact]
    public async Task Projektion_hinter_dem_Reader_und_Store_Klasse_sind_Code_Fakten()
    {
        var board = await BoardAsync();
        JsonObject Objekt(string sammlung, string name) => (board[sammlung] as JsonArray)!.OfType<JsonObject>().First(x => (string?)x["name"] == name);
        // Hinter dem Reader steht, wer in denselben Store schreibt — aus den Fähigkeiten, nicht aus einem Typ-Argument.
        Objekt("reader", "LeihAuskunftLeser")["projektionen"]!.AsArray().Select(x => (string)x!).Should().Equal("Leihliste");
        Objekt("reader", "Importauskunft")["projektionen"]!.AsArray().Select(x => (string)x!).Should().Equal("Importfortschritt");
        // Die Store-Klasse aus der Basisliste der Implementierung (über die Basisklasse): 1 Marten, 2 Dateien, 3 Senke.
        int[] Klassen(string store) => Objekt("stores", store)["klassen"]!.AsArray().Select(x => (int)x!).ToArray();
        Klassen("ILeihBuch").Should().Equal(1);
        Klassen("IImportUebersicht").Should().Equal(2);
        Klassen("IArtikelprotokoll").Should().Equal(3);
        Objekt("projektionen", "Artikelzaehlung")["mindestensEinmal"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Details_klappen_in_ihren_Besitzer_ein_Inseln_bleiben_sichtbar_markiert()
    {
        var board = await BoardAsync();
        var dec = "dec:" + Id(board, "decider", "command", "LeiheAus");
        Karte(board, dec)["vertreter"]!.AsArray().Select(x => (string)x!).Should().Equal("rec:LeiheAus");
        Karte(board, "rec:Signatur")["vertreter"]!.AsArray().Select(x => (string)x!).Should().Contain(["rec:LeiheAus", "rec:Ausgeliehen"]);
        Karte(board, "rec:LeiheAus").ContainsKey("vertreter").Should().BeFalse("eine Karte, die niemandem gehört, vertritt sich selbst");
        // Der geteilte Zähler hat keinen Store und keine Nachbarn: eine Insel.
        Karte(board, "rm:" + Id(board, "readModels", "name", "Ausleihzaehler"))["insel"]!.GetValue<bool>().Should().BeTrue();
        Karte(board, "rec:LeiheAus").ContainsKey("insel").Should().BeFalse();
    }

    [Fact]
    public async Task Die_statische_Kette_folgt_dem_Nachrichtenfluss()
    {
        var board = await BoardAsync();
        var sicht = Sicht.Aus(board);
        var kette = sicht.KetteFuer("rec:LeiheAus", details: true);
        var dec = "dec:" + Id(board, "decider", "command", "LeiheAus");
        kette.Should().Contain([dec, "rec:Ausgeliehen", "agg:Leihvorgang", "prj:" + Id(board, "projektionen", "name", "Leihliste")]);
        kette.Should().NotContain("rec:MeldeSchaden", "die Kette läuft nicht über den Besitzer (Aggregat) in fremde Commands");
    }

    [Fact]
    public async Task Passt_urteilt_nach_Anschluss_und_Grammatik()
    {
        var board = await BoardAsync();
        var sicht = Sicht.Aus(board);
        var leiheAus = Id(board, "decider", "command", "LeiheAus");
        var gibZurueck = Id(board, "decider", "command", "GibZurueck");
        Sicht.Port P(string key, JsonObject info) => new(key, info);
        // Decider-Eingang ⊕ → ein Command: LeiheAus entscheidet schon ein anderer Decider (Kardinalität „genau 1“) → gesperrt mit Regel.
        var q = P("dec:cmd:" + gibZurueck, new JsonObject { ["type"] = "cmd", ["dir"] = "in", ["dec"] = gibZurueck });
        var u = sicht.Passt(q, [
            P("k1", new JsonObject { ["type"] = "cmd", ["dir"] = "out", ["rec"] = "LeiheAus" }),
            P("k2", new JsonObject { ["type"] = "cmd", ["dir"] = "out", ["rec"] = "GibZurueck" }),
            P("k3", new JsonObject { ["type"] = "evtOut", ["dir"] = "out", ["rec"] = "Ausgeliehen" }),
        ], new HashSet<string>());
        u.Passt.Should().Equal("k2");
        u.Gesperrt.Should().ContainSingle(g => g.Key == "k1" && g.Text.Contains("Decider (Leihvorgang)"));
        // Dieselbe Stelle (der Decider, der LeiheAus schon entscheidet) bleibt verbindbar; ein schon gezeichneter Partner bleibt lösbar.
        var q2 = P("dec:cmd:" + leiheAus, new JsonObject { ["type"] = "cmd", ["dir"] = "in", ["dec"] = leiheAus });
        sicht.Passt(q2, [P("k1", new JsonObject { ["type"] = "cmd", ["dir"] = "out", ["rec"] = "LeiheAus" })], new HashSet<string>()).Passt.Should().Equal("k1");
        sicht.Passt(q, [P("k1", new JsonObject { ["type"] = "cmd", ["dir"] = "out", ["rec"] = "LeiheAus" })], new HashSet<string> { "k1" }).Passt.Should().Equal("k1");
    }

    // ── P7.4.5: die zwei Seiten einer Nachricht kommen vom Server ──

    [Fact]
    public async Task Partner_einer_Nachricht_mit_Loesen_als_Beschreibung()
    {
        var board = await BoardAsync();
        var p = board["sicht"]!["partner"]!.AsObject();
        static IEnumerable<JsonObject> Zeilen(JsonNode? n) => n!.AsArray().OfType<JsonObject>();
        var leihe = p["LeiheAus"]!;
        var dec = "dec:" + Id(board, "decider", "command", "LeiheAus");
        Zeilen(leihe["aus"]).Should().Contain(z => (string?)z["id"] == dec && (string?)z["text"] == "Decide @ Leihvorgang");
        // ◀ kommt aus: der Akteur, der den Command hineingeben darf — ✕ entzieht das Recht (Liste „darf“ der Akteur-Karte).
        var theke = Zeilen(leihe["ein"]).Single(z => (string?)z["text"] == "Akteur Theke");
        theke["mark"]!.GetValue<string>().Should().Be("darf");
        theke["loesen"]!["feld"]!.GetValue<string>().Should().Be("darf");
        theke["loesen"]!["wert"]!.GetValue<string>().Should().Be("LeiheAus");
        Zeilen(p["Ausgeliehen"]!["ein"]).Should().Contain(z => (string?)z["id"] == dec);
        // Funktionen nach ihrer Signatur: die Schätzung gibt SchadenGeschaetzt aus (◀), das Gutachten nimmt es (▶); die Mahnung nimmt, was das
        //   Gutachten ausgibt.
        var schaetzung = "fb:" + Id(board, "bausteinFunktionen", "name", "Schadensschaetzer");
        var gutachten = "fb:" + Id(board, "bausteinFunktionen", "name", "Gutachtenanfrage");
        var mahnung = "fb:" + Id(board, "bausteinFunktionen", "name", "MahnungNachSchaetzung");
        Zeilen(p["SchadenGeschaetzt"]!["ein"]).Should().Contain(z => (string?)z["id"] == schaetzung && (string?)z["mark"] == "Ausgabe");
        Zeilen(p["SchadenGeschaetzt"]!["aus"]).Should().Contain(z => (string?)z["id"] == gutachten && (string?)z["text"] == "ƒ Gutachtenanfrage.Auf(SchadenGeschaetzt)");
        Zeilen(p["GutachtenErhalten"]!["aus"]).Should().Contain(z => (string?)z["id"] == mahnung && (string?)z["mark"] == "Auf");
        // Wer ein Fakt hört (sein Client reagiert darauf), steht auf der ▶-Seite — ✕ nimmt ihm das Hören.
        var archiv = Zeilen(p["BegutachtungAngefordert"]!["aus"]).Single(z => (string?)z["text"] == "Akteur Archiv");
        archiv["mark"]!.GetValue<string>().Should().Be("Kenntnis");
        archiv["loesen"]!["feld"]!.GetValue<string>().Should().Be("hoert");
        Zeilen(p["MahnungEroeffnet"]!["aus"]).Should().Contain(z => (string?)z["text"] == "Akteur Gutachterin" && (string?)z["mark"] == "Kenntnis");
    }

    // ── Graph-Karten (docs/04 §4.4): Knoten aus den Parametern, Köpfe aus [Kopf], Kanten aus [Von], Ausgänge daraus ──

    [Fact]
    public async Task Ein_Graph_ist_eine_Karte_mit_Knoten_Koepfen_Ausgaengen_und_Kanten_aus_Kopf_und_Von()
    {
        var board = await BoardAsync();
        var g = (board["graphen"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == "Schadensbewertung");
        g["knoten"]!.AsArray().Select(k => $"{(string?)k!["name"]}:{(string?)k["typ"]}").Should()
            .Equal("Aufnahme:Schadensaufnahme", "Schaetzung:Schadensschaetzer", "Gutachten:Gutachtenanfrage", "Mahnung:MahnungNachSchaetzung");
        g["knoten"]!.AsArray().Select(k => $"{(string?)k!["name"]}:{(bool?)k["kopf"]}:{string.Join("+", k["von"]!.AsArray().Select(v => (string?)v))}").Should()
            .Equal("Aufnahme:True:", "Schaetzung:False:Aufnahme", "Gutachten:False:Schaetzung", "Mahnung:False:Gutachten");
        g["koepfe"]!.AsArray().Select(x => (string?)x).Should().Equal("Schaetze");
        g["ausgaenge"]!.AsArray().Select(x => (string?)x).Should().BeEquivalentTo(["VorOrt", "NichtSchaetzbar", "Mahnbetrag"]);
        g["kanten"]!.AsArray().Select(k => $"{(string?)k!["von"]} -{(string?)k["typ"]}-> {(string?)k["nach"]}").Should().BeEquivalentTo([
            "Aufnahme -SchadenErfasst-> Schaetzung", "Schaetzung -SchadenGeschaetzt-> Gutachten", "Gutachten -GutachtenErhalten-> Mahnung"]);
        // Die Karte der Sicht nennt ihre Knoten (Funktionen) als Kanten; ein Graph im Graphen ist ein Knoten wie eine Funktion.
        var gr = "gr:" + (string)g["_id"]!;
        Karte(board, gr)["art"]!.GetValue<string>().Should().Be("graph");
        var kanten = board["sicht"]!["kanten"]!.AsArray().Select(k => (string)k![0]! + "→" + (string)k[1]!).ToList();
        kanten.Should().Contain(gr + "→fb:" + Id(board, "bausteinFunktionen", "name", "Schadensaufnahme"));
        var messkette = "gr:" + Id(board, "graphen", "name", "Messkette");
        kanten.Should().Contain(messkette + "→gr:" + Id(board, "graphen", "name", "Messwertaufbereitung"));
        // Eine Funktion ohne Eingang ist kein Knoten: jeder Graph nimmt am Kopf einen Command (hier macht ihn eine Übersetzung aus dem Rohwert der
        //   Sensorabfrage); die Kanten des inneren Graphen sind aufgefaltet.
        var mk = (board["graphen"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == "Messkette");
        mk.ContainsKey("quelle").Should().BeFalse();
        mk["koepfe"]!.AsArray().Select(x => (string?)x).Should().Equal("NimmMesswert");
        mk["kanten"]!.AsArray().Select(k => (string?)k!["nach"]).Should().Contain("Aufbereitung.Plausi");
    }

    [Fact]
    public async Task Eine_Funktion_nennt_ihre_Eingaenge_und_eine_ohne_Eingang_was_sie_meldet()
    {
        var board = await BoardAsync();
        JsonObject F(string name) => (board["bausteinFunktionen"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == name);
        static string Ports(JsonObject f) => string.Join(" || ", f["eingaenge"]!.AsArray().OfType<JsonObject>().Select(e => (string?)e["eingang"]));
        Ports(F("MahnungNachSchaetzung")).Should().Be("GutachtenErhalten", "ein Auf, eine Nachricht");
        Ports(F("Alarmquittung")).Should().Be("PerAnrufErreicht || PerFunkErreicht", "zwei Wege, je einer ein Auf");
        Ports(F("Prognosemodell")).Should().Be("Geglaettet<Kurzfenster> || Geglaettet<Langfenster>", "zusammengeführt im Zustand, je Glättung ein Auf");
        Ports(F("Pruefungsstart")).Should().Be("Scan || Gestartet", "ein Command und die Antwort auf den eigenen Command (aus dem Event übersetzt)");
        Ports(F("Messwertannahme")).Should().Be("NimmMesswert", "am Kopf der Messkette nimmt sie einen Command des Katalogs, keine Meldung");
        // Eine Funktion ohne Eingang steht in einer eigenen Liste mit dem, was sie meldet, und ihrem Konstruktor (Konfig, Technik).
        (board["bausteinFunktionen"] as JsonArray)!.OfType<JsonObject>().Should().NotContain(x => (string?)x["name"] == "Sensorabfrage");
        var q = (board["ohneEingang"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == "Sensorabfrage");
        q["meldet"]!.AsArray().Select(x => (string?)x).Should().Equal("Rohwert");
        q["zustand"].Should().BeNull("eine Funktion ohne Eingang hat keinen gesicherten Zustand — was sie zählt, merkt sie sich selbst");
        q["konfigs"]!.AsArray().OfType<JsonObject>().Select(k => (string?)k["record"]).Should().Equal("SensorabfrageKonfig");
        q.ContainsKey("framework").Should().BeFalse("sie liegt in der Anwendung (ihrem Katalog), nicht im Framework");
        // Was sie meldet, ist eine Meldung (kein Command); die Übersetzung nimmt sie wie jede andere nach dem Typ.
        var rohwert = (board["records"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == "Rohwert");
        ((string?)rohwert["kind"]).Should().Be("meldung");
        (board["uebersetzungen"] as JsonArray)!.OfType<JsonObject>().Single(x => (string?)x["name"] == "Rohwert_NimmMesswert_1")
            .ContainsKey("akteurSeite").Should().BeFalse("es gibt nur eine Art Übersetzung");
        // In der Sicht: eine Karte der Funktion ohne Eingang, ihr gehört die Meldung, und das Sensornetz darf, was ihre Übersetzung macht.
        var oe = "oe:" + (string)q["_id"]!;
        Karte(board, oe)["art"]!.GetValue<string>().Should().Be("ohneEingang");
        board["sicht"]!["besitz"]!["rec:Rohwert"]!.GetValue<string>().Should().Be(oe);
        Karte(board, oe)["akteure"]!.AsArray().Select(x => (string?)x).Should().Equal("Sensornetz");
    }

    // ── Die Fläche in acht Spalten und die Komposition eines Graphen (docs/10 §10.9) ──

    private static List<JsonObject> FlaechenKarten(JsonObject board) => board["sicht"]!["flaeche"]!["karten"]!.AsArray().OfType<JsonObject>().ToList();
    private static List<string> FlaechenKanten(JsonObject board) => board["sicht"]!["flaeche"]!["kanten"]!.AsArray().OfType<JsonObject>()
        .Select(k => $"{(string?)k["von"]} -{(string?)k["typ"]}/{(string?)k["art"]}-> {(string?)k["nach"]}").ToList();
    private static string Ports(JsonObject karte) => string.Join(" ", karte["ports"]!.AsArray().OfType<JsonObject>().Select(p =>
        ((string?)p["richtung"] == "ein" ? "◀" : "▶") + (string?)p["typ"] + ((bool?)p["eigen"] == true ? "*" : "")));

    [Fact]
    public async Task Die_Flaeche_ordnet_Karten_in_acht_Spalten_und_Nachrichten_als_Ports()
    {
        var board = await BoardAsync();
        var karten = FlaechenKarten(board);
        JsonObject K(string id) => karten.Single(k => (string?)k["id"] == id);
        // Keine Spalte Quellen: eine Funktion ohne Eingang ist kein Knoten eines Graphen, sie läuft als Instanz auf einem Rechner — die stehen je Umgebung
        //   auf den Karten der Spalte Rechner ganz links, daneben die Clients, die die Apps umsetzen.
        board["sicht"]!["flaeche"]!["spalten"]!.AsArray().Select(x => (string?)x).Should()
            .Equal("rechner", "clients", "ausgang", "graphen", "uebersetzungen", "aggregate", "projektionen", "eingang");
        // Ein Akteur steht zweimal: links mit dem, was er darf, rechts mit dem, was zu ihm kommt — dazu die Antworten auf seine Queries.
        var theke = "akt:" + Id(board, "akteure", "name", "Theke");
        ((string?)K(theke + "|aus")["spalte"]).Should().Be("ausgang");
        ((string?)K(theke + "|ein")["spalte"]).Should().Be("eingang");
        Ports(K(theke + "|aus")).Should().Contain("▶LeiheAus").And.Contain("▶OffeneAusleihen");
        Ports(K(theke + "|ein")).Should().Contain("◀OffeneAusleihenAntwort");
        // Der Typ wird an seinem Besitzer deklariert: der Command am Aggregat, nicht beim Akteur.
        Ports(K("agg:Leihvorgang")).Should().Contain("◀LeiheAus*").And.Contain("▶Ausgeliehen*");
        // Nur oberste Graphen stehen auf der Fläche; ein Graph im Graphen steht in dessen Komposition.
        var messkette = "gr:" + Id(board, "graphen", "name", "Messkette");
        ((string?)K(messkette)["spalte"]).Should().Be("graphen");
        karten.Should().NotContain(k => (string?)k["id"] == "gr:" + Id(board, "graphen", "name", "Messwertaufbereitung"));
        // An den Kopf eines Graphen gibt ein Akteur: das Sensornetz an die Messkette, die Ablage an die Dateiannahme; dazu die Übersetzung, die aus dem
        //   Rohwert der Sensorabfrage den Kopf-Command macht — eine Übersetzung wie jede andere, in ihrer Spalte.
        var dateiannahme = "gr:" + Id(board, "graphen", "name", "Dateiannahme");
        var sensornetz = "akt:" + Id(board, "akteure", "name", "Sensornetz");
        var ablage = "akt:" + Id(board, "akteure", "name", "Ablage");
        karten.Should().NotContain(k => (string?)k["art"] == "quelle" || (string?)k["art"] == "ohneEingang");
        ((string?)K("ue:" + Id(board, "uebersetzungen", "name", "Rohwert_NimmMesswert_1"))["spalte"]).Should().Be("uebersetzungen");
        Ports(K(messkette)).Should().Contain("◀NimmMesswert");
        ((string?)K(messkette)["band"]).Should().NotBeNull();

        var kanten = FlaechenKanten(board);
        kanten.Should().NotContain(k => k.Contains("/quelle->"));
        kanten.Should().Contain($"{sensornetz}|aus -NimmMesswert/schreiben-> {messkette}");
        kanten.Should().Contain($"ue:{Id(board, "uebersetzungen", "name", "Rohwert_NimmMesswert_1")} -NimmMesswert/schreiben-> {messkette}");
        kanten.Should().Contain($"{ablage}|aus -NimmKatalogdateiAn/schreiben-> {dateiannahme}");
        kanten.Should().Contain($"{theke}|aus -LeiheAus/schreiben-> agg:Leihvorgang");
        // Ein Decide gibt keinen Command aus: den Kopf der Mahnbemessung gibt das Archiv hinein (es reagiert auf die Mahnung) — über die Übersetzung,
        //   die aus seiner Nachricht den Eingang des Katalogs macht (docs/04 §4.4).
        var archiv = "akt:" + Id(board, "akteure", "name", "Archiv");
        string Ue(string name) => "ue:" + Id(board, "uebersetzungen", "name", name);
        kanten.Should().Contain($"{archiv}|aus -BemesseMahnung/schreiben-> {Ue("BemesseMahnung_Bemesse_1")}");
        kanten.Should().Contain($"{Ue("BemesseMahnung_Bemesse_1")} -Bemesse/schreiben-> gr:{Id(board, "graphen", "name", "Mahnbemessung")}");
        kanten.Should().NotContain(k => k.StartsWith("agg:Leihvorgang -BemesseMahnung"));
        // Rücklauf: die Antwort (Event) an die Antwort-Übersetzung, die daraus den Kopf des Zeilenimports macht.
        kanten.Should().Contain($"agg:Importlauf -ImportGestartet/ruecklauf-> {Ue("ImportGestartet_KatalogBereit_1")}");
        kanten.Should().Contain($"{Ue("ImportGestartet_KatalogBereit_1")} -KatalogBereit/schreiben-> gr:{Id(board, "graphen", "name", "Zeilenimport")}");
        // Fakten gehen an die Eingangsseite der Akteure, Antworten als Lesefluss; die Begutachtung vor Ort geht über ihre Übersetzung an den
        //   Schadensfall, sein Fakt an das Archiv.
        kanten.Should().Contain($"gr:{Id(board, "graphen", "name", "Schadensbewertung")} -VorOrt/schreiben-> {Ue("VorOrt_BegutachteVorOrt_1")}");
        kanten.Should().Contain($"{Ue("VorOrt_BegutachteVorOrt_1")} -BegutachteVorOrt/schreiben-> agg:Schadensfall");
        kanten.Should().Contain($"agg:Schadensfall -BegutachtungAngefordert/kenntnis-> {archiv}|ein");
        kanten.Should().Contain($"agg:Leihvorgang -Ausgeliehen/kenntnis-> {archiv}|ein");
        kanten.Should().Contain(k => k.StartsWith("rdr:") && k.EndsWith($"-OffeneAusleihenAntwort/lesen-> {theke}|ein"));
        kanten.Should().Contain(k => k.StartsWith($"{theke}|aus -OffeneAusleihen/lesen-> rdr:"));
        // Ein Client verkörpert Akteure: eine Kante von seiner Karte zu deren linker Karte; die Akteure stehen ohne Gruppe.
        kanten.Should().Contain(k => k.StartsWith("cl:") && k.EndsWith($"/verkoerpert-> {theke}|aus"));
        karten.Where(k => (string?)k["art"] == "akteur").Should().OnlyContain(k => k["gruppe"] == null);
        // liest: die Offenzählung der Mahnbemessung liest über eine Lese-Fähigkeit des Katalogs den Store dahinter.
        kanten.Should().Contain(k => k.StartsWith($"gr:{Id(board, "graphen", "name", "Mahnbemessung")} -IZaehleOffeneAusleihen/liest-> sto:"));

        Sicht.Aus(board).FlaechenBefunde().Where(b => b.Schweregrad == "error").Should().BeEmpty();
    }

    [Fact]
    public async Task Die_Komposition_eines_Graphen_hat_Knoten_mit_Tiefe_Kanten_je_Von_und_Chips_fuer_den_Konstruktor()
    {
        var board = await BoardAsync();
        JsonObject Kompo(string graph) => board["sicht"]!["komposition"]!["gr:" + Id(board, "graphen", "name", graph)]!.AsObject();
        static List<JsonObject> Knoten(JsonObject k) => k["knoten"]!.AsArray().OfType<JsonObject>().ToList();
        static List<string> Kanten(JsonObject k) => k["kanten"]!.AsArray().OfType<JsonObject>()
            .Select(x => $"{(string?)x["von"]} -{(string?)x["typ"]}{((bool?)x["verlierbar"] == true ? "~" : "")}-> {(string?)x["nach"]}").ToList();
        // Generisch: je Glättung ihr Typargument, die Kante trägt den eingesetzten Typ; der Zusammenführer steht eine Stufe tiefer.
        var prognose = Kompo("Prognose");
        Knoten(prognose).Select(k => $"{(string?)k["name"]}:{(int?)k["tiefe"]}").Should().Equal("Tendenz:0", "Kurz:1", "Lang:1", "Modell:2");
        Kanten(prognose).Should().Contain(["Kurz -Geglaettet<Kurzfenster>-> Modell", "Lang -Geglaettet<Langfenster>-> Modell"]);
        Kanten(prognose).Should().NotContain("Kurz -Geglaettet<Langfenster>-> Modell");
        var modell = Knoten(prognose).Single(k => (string?)k["name"] == "Modell");
        modell["konstruktor"]!.AsArray().OfType<JsonObject>().Select(c => $"{(string?)c["art"]}:{(string?)c["typ"]}").Should()
            .Contain(["zustand:IZustand<Gewichte>", "technik:IStatistik"]);
        // Verlierbar steht an der Kante; ein Graph im Graphen ist ein Knoten mit seinen Köpfen und Ausgängen.
        Kanten(Kompo("Kartenausgabe")).Should().Contain(x => x.StartsWith("Filter -") && x.EndsWith("~-> Daumen"))
            .And.Contain(x => x.StartsWith("Filter -") && x.EndsWith("-> Vorschau") && !x.Contains('~'));
        var messkette = Kompo("Messkette");
        Knoten(messkette).Single(k => (string?)k["name"] == "Annahme")["kopf"]!.GetValue<bool>().Should().BeTrue();
        Knoten(messkette).Should().NotContain(k => k.ContainsKey("quelle"));
        ((string?)Knoten(messkette).Single(k => (string?)k["name"] == "Aufbereitung")["art"]).Should().Be("graph");
        Kanten(messkette).Should().Contain("Annahme -Messwert-> Aufbereitung");
        // Wer an den Kopf gibt: der Akteur, der den Kopf-Command darf, und die Funktion ohne Eingang, deren Meldung eine Übersetzung zu ihm macht.
        var geben = messkette["geben"]!.AsArray().OfType<JsonObject>().Single(x => (string?)x["typ"] == "NimmMesswert");
        geben["akteure"]!.AsArray().Select(x => (string?)x).Should().Equal("Sensornetz");
        var meldung = geben["meldungen"]!.AsArray().OfType<JsonObject>().Single();
        ((string?)meldung["uebersetzung"]).Should().Be("Rohwert_NimmMesswert_1");
        meldung["ohneEingang"]!.AsArray().Select(x => (string?)x).Should().Equal("Sensorabfrage");
        Kompo("Messwertaufbereitung")["eltern"]!.AsArray().Select(x => (string?)x).Should().Equal("gr:" + Id(board, "graphen", "name", "Messkette"));
        // Technik mit ihren Umsetzungen am Knoten, Lese-Fähigkeiten als „liest“.
        var pruefer = Knoten(Kompo("Seitenpruefungslauf")).Single(k => (string?)k["name"] == "Pruefer");
        var leser = pruefer["konstruktor"]!.AsArray().OfType<JsonObject>().Single(c => (string?)c["typ"] == "ISeitenleser");
        ((string?)leser["art"]).Should().Be("technik");
        leser["umsetzungen"]!.AsArray().Select(x => (string?)x).Should().BeEquivalentTo(["Lichtpruefung", "Handpruefung"]);
        Knoten(Kompo("Mahnbemessung")).Single()["liest"]!.AsArray().Select(x => (string?)x).Should().Equal("IZaehleOffeneAusleihen");

        // Der Baukasten: Funktionen mit Verwendung und Typargumenten, Technik, Konfig und die Nachrichten, die nur Funktionen ausgeben.
        var bk = board["sicht"]!["baukasten"]!.AsObject();
        var glaettung = bk["funktionen"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["name"] == "Glaettung");
        glaettung["typargumente"]!.AsArray().Select(x => (string?)x).Should().BeEquivalentTo(["Kurzfenster", "Langfenster"]);
        bk["funktionen"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["name"] == "Kantenglaettung")["verwendet"]!.AsArray()
            .Select(x => (string?)x).Should().Equal("gr:" + Id(board, "graphen", "name", "Kartenfilter"));
        bk["technik"]!.AsArray().OfType<JsonObject>().Should().Contain(t => (string?)t["name"] == "ISeitenleser");
        bk["konfig"]!.AsArray().OfType<JsonObject>().Should().Contain(c => (string?)c["name"] == "GutachtenKonfig");
        // Die Funktionen ohne Eingang im Baukasten (statt des Katalogs des Frameworks): was sie melden und für wen; ihre Konfig nutzt die Funktion.
        var sensorabfrage = bk["ohneEingang"]!.AsArray().OfType<JsonObject>().Single(q => (string?)q["name"] == "Sensorabfrage");
        sensorabfrage["meldet"]!.AsArray().Select(x => (string?)x).Should().Equal("Rohwert");
        sensorabfrage["fuer"]!.AsArray().OfType<JsonObject>().Select(x => (string?)x["akteur"]).Should().Equal("Sensornetz");
        bk.ContainsKey("katalog").Should().BeFalse();
        bk["konfig"]!.AsArray().OfType<JsonObject>().Single(c => (string?)c["name"] == "SensorabfrageKonfig")["genutztVon"]!.AsArray()
            .Select(x => (string?)x).Should().Equal((string?)sensorabfrage["karte"]);
        bk["nachrichten"]!.AsArray().OfType<JsonObject>().Should().Contain(n =>
            (string?)n["typ"] == "SeiteZuPruefen" && (string?)n["besitzer"] == "fb:" + Id(board, "bausteinFunktionen", "name", "Pruefungsstart"));
    }
}
