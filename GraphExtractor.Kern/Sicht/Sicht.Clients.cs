using System.Text.Json.Nodes;
using Abstractions;

namespace GraphExtractor;

// DIE APP-INSTANZEN UND DIE INSTANZEN DER FUNKTIONEN OHNE EINGANG der Fläche (docs/10 §10.9, docs/04 §4.7): je Umgebung und Rechner die Instanzen,
//   die dort laufen — Apps (apps/<instanz>.json: App, Rechner, Port, Token, Start) und Funktionen ohne Eingang (funktionen/<instanz>.json: Funktion,
//   Rechner, Token, Werte) —, geprüft wie beim Start (dieselben Regeln wie Infrastructure.Funktionen.FunktionsInstanzen.Aus): die App bzw. die Funktion
//   gibt es, das Token gibt es; je Meldung der Funktion mindestens eine Übersetzung; ein Akteur des Tokens darf, was die Übersetzungen machen; eine
//   Annahme mit Pfad (je Umgebung eindeutig) und Port; die Werte gehören zur Konfig der Funktion. Dazu die Kanten der Fläche: Rechner → Client (die App
//   setzt ihn um) und Meldung einer Instanz → Übersetzung (nach dem Typ). Gerechnet aus dem Board und rahmen.umgebungen (roh, Platzhalter bleiben stehen);
//   der Editor wählt nur die aktive Umgebung.
public sealed partial class Sicht
{
    /// <summary>Die Umgebungen roh (<c>rahmen.umgebungen</c>): Name → Inhalt der <c>umgebung.json</c> (mit <c>Graphen</c> und <c>Apps</c>).</summary>
    private IEnumerable<(string Name, JsonObject Inhalt)> UmgebungenRoh() =>
        Eintraege(_board["rahmen"]?["umgebungen"] as JsonObject).Where(e => e.Value is JsonObject).Select(e => (e.Key, (JsonObject)e.Value!));

    /// <summary>Die App des Codes namens <paramref name="name"/>.</summary>
    private JsonObject? AppNamens(string name) => _apps.FirstOrDefault(a => S(a, "name") == name);

    /// <summary>Die Felder der Konfig-Records einer Funktion ohne Eingang in ihrer Reihenfolge: Name → Typ.</summary>
    private static List<(string Feld, string Typ)> OhneEingangFelder(JsonObject q) =>
        Alle(q["konfigs"]).SelectMany(c => Alle(c["felder"])).Select(f => (S(f, "feld"), S(f, "typ"))).ToList();

    /// <summary>Ein Wert aus der rohen Datei als Text (eine Liste kommagetrennt).</summary>
    private static string WertText(JsonNode? n) => n switch
    {
        null => "",
        JsonArray a => string.Join(", ", a.Select(x => x?.ToString() ?? "")),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString(),
    };

    /// <summary>Die Tokens einer Umgebung (<c>Identitaeten:Tokens</c>): Token → Akteure; null ohne Abschnitt (ohne Tor).</summary>
    private static Dictionary<string, List<string>>? TokensRoh(JsonObject inhalt) =>
        inhalt[UmgebungsAbschnitte.Identitaeten]?["Tokens"] is JsonObject t
            ? Eintraege(t).ToDictionary(x => x.Key, x => x.Value is JsonArray a ? a.Select(v => WertText(v)).ToList() : AkteurTokens.Akteure(WertText(x.Value)).ToList(),
                StringComparer.Ordinal)
            : null;

    /// <summary>Die App-Instanzen einer Umgebung roh: Name → Inhalt (nur Objekte).</summary>
    private static IEnumerable<(string Name, JsonObject Inhalt)> AppsRoh(JsonObject inhalt) =>
        Eintraege(inhalt[UmgebungsAbschnitte.Apps] as JsonObject).Where(e => e.Value is JsonObject).Select(e => (e.Key, (JsonObject)e.Value!));

    /// <summary>Der Rechner einer App-Instanz (ohne Angabe <c>localhost</c>, wie im Lader).</summary>
    private static string AppRechner(JsonObject i) => WertText(i[nameof(AppInstanzKonfig.Rechner)]) is { Length: > 0 } r ? r : Rechnerregeln.Standard;

    /// <summary>Der Port einer App-Instanz (0 = keiner).</summary>
    private static int AppPort(JsonObject i) => int.TryParse(WertText(i[nameof(AppInstanzKonfig.Port)]), out var p) ? p : 0;

    /// <summary>
    /// <c>flaeche.rechner[Umgebung].apps</c>, <c>.funktionen</c>, <c>.karten</c> und <c>.kanten</c>: je App-Instanz und je Instanz einer Funktion ohne
    /// Eingang ihre Daten samt Befunden (wie beim Start), je Rechner des Pools eine Karte der Spalte Rechner, die Kanten Rechner → Client und Meldung →
    /// Übersetzung. <paramref name="rechnerBefunde"/> sind die Befunde der Rechnerregeln (Pool, Port).
    /// </summary>
    private (JsonObject Apps, JsonObject Funktionen, JsonArray Karten, JsonArray Kanten) AppInstanzenJson(JsonObject inhalt, IReadOnlyCollection<string> pool,
        IReadOnlyList<string> backend, IReadOnlyList<Rechnerbefund> rechnerBefunde)
    {
        var apps = new JsonObject();
        var kanten = new JsonArray();
        var tokens = TokensRoh(inhalt);
        foreach (var (name, i) in AppsRoh(inhalt).OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var befunde = rechnerBefunde.Where(b => b.Karte == Rechnerregeln.AppKarte(name)).Select(b => b.Text).ToList();
            var appName = S(i, nameof(AppInstanzKonfig.App));
            var rechner = AppRechner(i);
            var token = WertText(i[nameof(AppInstanzKonfig.Token)]);
            var ap = AppNamens(appName);
            var cl = ap == null ? null : _clients.FirstOrDefault(c => S(c, "name") == S(ap, "client"));
            foreach (var k in Eintraege(i).Select(e => e.Key).Where(k => !AppInstanzKonfig.Felder.Contains(k)))
                befunde.Add($"„{k}“ ist kein Feld (bekannt: {string.Join(", ", AppInstanzKonfig.Felder)})");
            if (appName.Length == 0) befunde.Add("keine App genannt");
            else if (ap == null) befunde.Add($"eine App „{appName}“ gibt es nicht (record {appName} : IApp<Client>)");
            var verk = cl == null ? [] : L(cl, "verkoerpert").ToList();
            if (token.Length > 0 && tokens != null)
            {
                if (!tokens.TryGetValue(token, out var ta)) befunde.Add($"das Token „{token}“ gibt es nicht (Identitaeten:Tokens)");
                else if (cl != null && !verk.Any(ta.Contains)) befunde.Add($"das Token „{token}“ nennt keinen Akteur von {S(cl, "name")} ({string.Join(", ", verk)})");
            }
            var start = i[nameof(AppInstanzKonfig.Start)] as JsonObject;
            apps[name] = new JsonObject
            {
                ["app"] = appName, ["appKarte"] = ap == null ? "" : "ap:" + S(ap, "_id"),
                ["client"] = cl == null ? "" : S(cl, "name"), ["clientKarte"] = cl == null ? "" : "cl:" + S(cl, "_id"),
                ["rechner"] = rechner, ["port"] = AppPort(i), ["token"] = token,
                ["start"] = start == null ? "" : WertText(start["Skript"]) is { Length: > 0 } sk ? sk : WertText(start["Projekt"]),
                ["befunde"] = Arr(befunde),
            };
            if (cl != null && pool.Contains(rechner))
                kanten.Add(new JsonObject { ["von"] = "re:" + rechner, ["nach"] = "cl:" + S(cl, "_id"), ["typ"] = appName, ["art"] = "app", ["app"] = name });
        }
        var funktionen = FunktionsInstanzenJson(inhalt, tokens, pool, rechnerBefunde, kanten);
        var karten = new JsonArray(pool.Select(r => (JsonNode)new JsonObject
        {
            ["id"] = "re:" + r, ["karte"] = "", ["art"] = "rechner", ["name"] = r, ["spalte"] = "rechner", ["ports"] = new JsonArray(),
        }).ToArray());
        return (apps, funktionen, karten, kanten);
    }

    /// <summary>Die Instanzen der Funktionen ohne Eingang einer Umgebung roh: Name → Inhalt (nur Objekte).</summary>
    private static IEnumerable<(string Name, JsonObject Inhalt)> FunktionenRoh(JsonObject inhalt) =>
        Eintraege(inhalt[UmgebungsAbschnitte.Funktionen] as JsonObject).Where(e => e.Value is JsonObject).Select(e => (e.Key, (JsonObject)e.Value!));

    /// <summary>Der Rechner der Instanz einer Funktion ohne Eingang (ohne Angabe <c>localhost</c>, wie im Lader).</summary>
    private static string FunktionsRechner(JsonObject i) =>
        WertText(i[nameof(FunktionsInstanzKonfig.Rechner)]) is { Length: > 0 } r ? r : Rechnerregeln.Standard;

    /// <summary>Der Port der Instanz einer Funktion ohne Eingang (0 = keiner).</summary>
    private static int FunktionsPort(JsonObject i) => int.TryParse(WertText(i[nameof(FunktionsInstanzKonfig.Port)]), out var p) ? p : 0;

    /// <summary>
    /// <c>flaeche.rechner[Umgebung].funktionen</c>: je Instanz einer Funktion ohne Eingang die Funktion, Rechner, Token, der abgeleitete Akteur, je Meldung
    /// ihre Übersetzungen (nach dem Typ) und die ersten Werte, mit den Befunden des Starts. Die Kanten Meldung → Übersetzung kommen in <paramref name="kanten"/>.
    /// </summary>
    private JsonObject FunktionsInstanzenJson(JsonObject inhalt, Dictionary<string, List<string>>? tokens, IReadOnlyCollection<string> pool,
        IReadOnlyList<Rechnerbefund> rechnerBefunde, JsonArray kanten)
    {
        var aus = new JsonObject();
        var instanzen = FunktionenRoh(inhalt).OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        // Die Pfade der Annahmen dieser Umgebung (je Pfad die Instanzen, die ihn nennen) — ein Pfad gehört genau einer.
        var pfade = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, i) in instanzen)
            if (OhneEingangNamens(S(i, nameof(FunktionsInstanzKonfig.Funktion))) is { } oe && B(oe, "annahme")
                && Annahmevertrag.Normal(WertText(i[Annahmevertrag.Pfad])) is { Length: > 0 } p)
                (pfade.TryGetValue(p, out var l) ? l : pfade[p] = []).Add(name);
        foreach (var (name, i) in instanzen)
        {
            var befunde = rechnerBefunde.Where(b => b.Karte == Rechnerregeln.FunktionsKarte(name)).Select(b => b.Text).ToList();
            var funktion = S(i, nameof(FunktionsInstanzKonfig.Funktion));
            var rechner = FunktionsRechner(i);
            var token = WertText(i[nameof(FunktionsInstanzKonfig.Token)]);
            var oe = OhneEingangNamens(funktion);
            if (funktion.Length == 0) befunde.Add("keine Funktion genannt");
            else if (oe == null) befunde.Add($"{funktion} ist keine Funktion ohne Eingang (IAsyncEnumerable<T> Auf(CancellationToken) bzw. eine Annahme)");
            // Wer hineingibt: ein Akteur des Tokens (ohne Tor jeder), der alles darf, was die Übersetzungen machen.
            IReadOnlyList<string> kandidaten = _akteure.Select(a => S(a, "name")).Order(StringComparer.Ordinal).ToList();
            if (tokens != null)
            {
                if (token.Length == 0) befunde.Add("kein Token — eine Instanz gibt im Namen eines Akteurs hinein (Identitaeten:Tokens)");
                else if (!tokens.TryGetValue(token, out var ta)) befunde.Add($"das Token „{token}“ gibt es nicht (Identitaeten:Tokens)");
                else kandidaten = ta;
            }
            var meldet = new JsonArray();
            var ziele = new List<string>();
            foreach (var m in oe == null ? [] : Meldet(oe))
            {
                var us = _uebersetzungen.Where(u => Basis(S(u, "ein")) == Basis(m)).ToList();
                if (us.Count == 0) befunde.Add($"keine Übersetzung nimmt {m} — class {m}_{{Command}}_1({m} source) : ITranslate<{m}, {{Command}}>");
                ziele.AddRange(us.Select(u => Basis(S(u, "aus"))));
                meldet.Add(new JsonObject
                {
                    ["typ"] = m,
                    ["uebersetzungen"] = new JsonArray(us.Select(u => (JsonNode)new JsonObject
                        { ["name"] = S(u, "name"), ["karte"] = "ue:" + S(u, "_id"), ["ziel"] = Basis(S(u, "aus")) }).ToArray()),
                });
                if (pool.Contains(rechner))
                    foreach (var u in us)
                        kanten.Add(new JsonObject
                        {
                            ["von"] = "re:" + rechner, ["nach"] = "ue:" + S(u, "_id"), ["typ"] = S(u, "ein"), ["art"] = "eingang", ["eingang"] = name,
                        });
            }
            // Ohne Übersetzung gibt sie nichts hinein — dann ist noch kein Akteur bestimmt (die Zeile sagt, dass eine fehlt).
            var akteur = ziele.Count == 0 ? null : kandidaten.FirstOrDefault(an => _akteure.FirstOrDefault(a => S(a, "name") == an) is { } a
                && ziele.All(z => L(a, "darf").Any(d => Basis(d) == z)));
            if (akteur == null && ziele.Count > 0)
                befunde.Add($"kein Akteur{(token.Length > 0 ? " des Tokens " + token : "")} darf, was sie hineingibt ({string.Join(", ", ziele.Distinct())})");
            else if (akteur != null && kandidaten.Count(an => _akteure.FirstOrDefault(a => S(a, "name") == an) is { } a
                         && ziele.All(z => L(a, "darf").Any(d => Basis(d) == z))) > 1)
                befunde.Add($"mehrere Akteure{(token.Length > 0 ? " des Tokens " + token : "")} dürfen, was sie hineingibt — es gibt {akteur} hinein (der erste)");
            if (oe != null)
            {
                var felder = OhneEingangFelder(oe).Select(x => x.Feld).ToHashSet(StringComparer.Ordinal);
                foreach (var (k, _) in i)
                    if (!FunktionsInstanzKonfig.Rahmenfelder.Contains(k) && !felder.Contains(k))
                        befunde.Add($"„{k}“ ist kein Wert von {funktion} (Felder: {string.Join(", ", felder.Order(StringComparer.Ordinal).DefaultIfEmpty("keine"))})");
                if (B(oe, "annahme"))
                {
                    if (FunktionsPort(i) <= 0) befunde.Add($"{funktion} nimmt an — die Instanz braucht einen Port, auf dem ihr Rechnerdienst annimmt");
                    var pfad = Annahmevertrag.Normal(WertText(i[Annahmevertrag.Pfad]));
                    if (pfad.Length == 0) befunde.Add($"der Wert „{Annahmevertrag.Pfad}“ fehlt — unter ihm nimmt der Rechnerdienst an (POST {Annahmevertrag.Route}/<{Annahmevertrag.Pfad}>)");
                    else if (pfade.TryGetValue(pfad, out var mit) && mit.Count > 1)
                        befunde.Add($"Pfad „{pfad}“ nennen mehrere Instanzen ({string.Join(", ", mit)}) — ein Pfad gehört je Umgebung genau einer");
                }
            }
            // Die wichtigsten Werte: die gesetzten Felder der Konfig der Funktion in ihrer Reihenfolge, höchstens zwei — ein Schlüssel nur verdeckt.
            var kurz = (oe == null ? [] : OhneEingangFelder(oe)).Where(f => i[f.Feld] != null).Take(2)
                .Select(f => (JsonNode)(f.Feld + ": " + (f.Feld == Annahmevertrag.Schluessel ? "•••" : WertText(i[f.Feld])))).ToArray();
            var o = new JsonObject
            {
                ["funktion"] = funktion, ["rechner"] = rechner, ["token"] = token, ["port"] = FunktionsPort(i), ["akteur"] = akteur ?? "",
                ["annahme"] = oe != null && B(oe, "annahme"), ["meldet"] = meldet, ["kurz"] = new JsonArray(kurz), ["befunde"] = Arr(befunde),
            };
            if (oe != null && OhneEingangKarte(oe) is { } qk) o["funktionsKarte"] = qk;
            aus[name] = o;
        }
        return aus;
    }

    /// <summary>
    /// Die Befunde der Kanten aus Instanzen für die Paritätsprüfung: jede beginnt an einem Rechner des Pools und endet an einer Client-Karte bzw. am
    /// Eingang einer Übersetzung.
    /// </summary>
    private IEnumerable<(string Schweregrad, string Meldung)> AppKantenBefunde(FlaechenBild f)
    {
        var karte = f.Karten.ToDictionary(k => k.Id, StringComparer.Ordinal);
        foreach (var (umgebung, u) in Eintraege(RechnerJson()))
        {
            var rechner = Alle(u?["karten"]).Select(k => S(k, "id")).ToHashSet(StringComparer.Ordinal);
            foreach (var k in Alle(u?["kanten"]))
            {
                if (!rechner.Contains(S(k, "von"))) yield return ("error", $"Fläche ({umgebung}): {S(k, "art")} von {S(k, "von")} ohne Rechner-Karte");
                var ok = S(k, "art") == "app"
                    ? karte.TryGetValue(S(k, "nach"), out var c) && c.Art == "client"
                    : karte.TryGetValue(S(k, "nach"), out var a) && a.Art == "uebersetzung" && a.Ports.Any(p => p.Richtung == "ein" && p.Typ == S(k, "typ"));
                if (!ok) yield return ("error", $"Fläche ({umgebung}): {S(k, "art")} {S(k, "app")}{S(k, "eingang")} endet an {S(k, "nach")} ohne Karte bzw. Port {S(k, "typ")}");
            }
        }
    }
}
