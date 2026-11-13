using System.Text.Json;
using DomainEditor;
using GraphExtractor;
using Werkbank;

// Der warme Workspace (Arbeitsbereich) lädt die Solution über MSBuild — der Locator muss vor dem ersten MSBuild-Typ registriert sein.
if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered) Microsoft.Build.Locator.MSBuildLocator.RegisterDefaults();

// Kommandozeile (ohne Web): „C# schreiben“ für ein Board-JSON — --trocken zeigt nur, was geschähe; --schreiben schreibt.
if (args.Length >= 2 && args[0] is "--trocken" or "--schreiben")
{
    var cliModell = BoardLeseseite.AusBoard(File.ReadAllText(args[1]));
    var cliBericht = DateiSchreiber.Schreibe(cliModell, SlnRoot(), trocken: args[0] == "--trocken");
    Console.WriteLine(JsonSerializer.Serialize(cliBericht, new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    }));
    return;
}

// Kommandozeile (ohne Web, ohne LLM): einen Kandidaten-Rumpf für einen Code-Block prüfen, wie die Konsole es vor dem
// Schreiben tut — --pruefe-rumpf <Slot-Id> <Datei mit Rumpf>. Schreibt nichts.
if (args.Length >= 3 && args[0] == "--pruefe-rumpf")
{
    using var cliArbeit = new Werkbank.Server.Arbeitsbereich(SlnRoot());
    var cliErgebnis = await new LlmKonsole(SlnRoot(), cliArbeit).PruefePerIdAsync(args[1], File.ReadAllText(args[2]));
    Console.WriteLine(JsonSerializer.Serialize(cliErgebnis, new JsonSerializerOptions { WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
var app = builder.Build();
app.UseCors();

// ── EINE Oberfläche: der Domänen-Editor unter /editor — statische Dateien aus wwwroot/editor (index.html, editor.css, editor.js). ──
// no-store: der Browser holt die Oberfläche immer frisch (sonst sieht man nach einem Editor-Update die alte Seite).
app.Use(async (ctx, next) =>
{
    var pfad = ctx.Request.Path.Value ?? "";
    if (pfad is "" or "/" or "/editor") { ctx.Response.Redirect("/editor/"); return; }
    if (pfad.StartsWith("/editor/", StringComparison.Ordinal)) ctx.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

// ── WERKBANK (CLAUDE.md W6, P3): ⟳ = bauen → Python-Basen → neu lesen → Daten prüfen → Infrastruktur → Host ersetzen.
//    Die Umgebung (Kopfzeile „Umgebung ▾") wählt Ports, DB und Cluster; der Host-Rahmen bearbeitet ihre Datei (generisches Formular).
var slnRoot = SlnRoot();
var werkbank = new Werkbank.Server.WerkbankServer(slnRoot);
// Der warme Workspace (P7.1) lädt sofort im Hintergrund — das erste Board ist da, bevor der Editor fragt.
_ = werkbank.Arbeitsbereich.StarteAsync();
app.Lifetime.ApplicationStopping.Register(werkbank.Arbeitsbereich.Dispose);

// ── EDITOR-MODUS: Modell → C# (der EINE Scaffolder) + Struktur-Prüfung. Umkehrung C# → Board. ──
// Das Board aus dem warmen Workspace (P7.1, W1): geänderte Dateien werden übernommen und warm neu gelesen. Lädt der Workspace (noch) nicht,
//   ein leeres Board mit dem Grund — eine Datei vom Datenträger gibt es nicht (Code = einzige Wahrheit).
app.MapGet("/api/editor/model", async (CancellationToken ct) =>
{
    string? grund = null;
    try { await werkbank.Arbeitsbereich.LiesAsync(ct); if (werkbank.Arbeitsbereich.BoardJson is { } board) return Results.Content(board, "application/json"); }
    catch (InvalidOperationException e) { grund = e.Message; }
    return Results.Json(new { schemaVersion = "1", aggregate = Array.Empty<object>(), fehler = grund ?? "Der Code ist noch nicht gelesen." });
});

// ── GESTEN (Werkbank P7.2): jede Bearbeitung im Editor ist ein Patch am Code — Karten ändern/anlegen/löschen, Umbenennen (Renamer), ↶.
//    Danach liest der warme Workspace neu; die Antwort trägt das Board (Code = einzige Wahrheit) und die Befunde der berührten Dateien.
var gestenJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
IResult GestenErgebnis(Werkbank.Server.GestenAntwort a)
{
    var o = JsonSerializer.SerializeToNode(a, gestenJson)!.AsObject();
    if (werkbank.Arbeitsbereich.BoardJson is { } board) o["board"] = System.Text.Json.Nodes.JsonNode.Parse(board);
    return Results.Content(o.ToJsonString(), "application/json");
}
app.MapPost("/api/werkbank/geste", async (System.Text.Json.Nodes.JsonObject b, CancellationToken ct) =>
    GestenErgebnis(await werkbank.Gesten.AendernAsync((string?)b["titel"] ?? "Geste", GraphExtractor.KartenDelta.AusJson(b), ct)));
app.MapPost("/api/werkbank/umbenennen", async (System.Text.Json.Nodes.JsonObject b, CancellationToken ct) =>
    GestenErgebnis(await werkbank.Gesten.UmbenennenAsync((string?)b["titel"] ?? "Umbenennen", (string?)b["datei"] ?? "", (int?)b["start"] ?? -1,
        (string?)b["neu"] ?? "", ct)));
// Rumpf-Edit (✎ am Rumpf-Port, P7.4): C# = Ort aus dem Board (_rumpf), Python = Anker der Client-Implementierung.
app.MapPost("/api/werkbank/rumpf", async (System.Text.Json.Nodes.JsonObject b, CancellationToken ct) =>
{
    var titel = (string?)b["titel"] ?? "✎ Rumpf";
    var text = (string?)b["text"] ?? "";
    var alt = (string?)b["alt"];
    if (b["python"] is System.Text.Json.Nodes.JsonObject py)
        return GestenErgebnis(await werkbank.Gesten.PythonRumpfAsync(titel, new Werkbank.PythonAnker((string?)py["datei"] ?? "", (string?)py["klasse"] ?? "",
            (string?)py["methode"] ?? "", (string?)py["signatur"]), text, alt, ct));
    var o = b["ort"] as System.Text.Json.Nodes.JsonObject;
    return GestenErgebnis(await werkbank.Gesten.RumpfAsync(titel, new GraphExtractor.RumpfOrt((string?)o?["datei"] ?? "", (int?)o?["start"] ?? -1,
        (int?)o?["ende"] ?? -1), text, alt, ct));
});
app.MapPost("/api/werkbank/rueckgaengig", async (CancellationToken ct) => GestenErgebnis(await werkbank.Gesten.RueckgaengigAsync(ct)));
// Kataloge (docs/07 §7.2): anlegen (Projekt, Solution, Referenz der Übersetzungen) und nutzen bzw. nicht mehr nutzen;
//   mit „nutzer“ nutzt ein Katalog den genannten, vorhandenen (Referenz in seiner Projektdatei).
app.MapPost("/api/werkbank/katalog", async (System.Text.Json.Nodes.JsonObject b, CancellationToken ct) =>
    GestenErgebnis((string?)b["katalog"] is { } katalog
        ? await werkbank.Gesten.KatalogNutzenAsync(katalog, (bool?)b["nutzen"] ?? true, ct)
        : await werkbank.Gesten.KatalogAsync((string?)b["name"] ?? "", (string?)b["nutzer"], ct)));
// ── ABLEITUNGEN (Werkbank P7.3): was das Board nicht schon trägt (board.sicht), fragt der Editor hier — gerechnet nur auf dem Server.
// ⊕: welche Kandidaten-Ports zu einem Port passen (Anschluss-Regel + DomainEditor.Grammatik); Ports sind gezeichnete Anschlüsse, darum schickt
//   der Editor Port und Kandidaten (Schlüssel + Beschreibung), der Server urteilt.
app.MapPost("/api/werkbank/passt", async (System.Text.Json.Nodes.JsonObject b, CancellationToken ct) =>
{
    await werkbank.Arbeitsbereich.LiesAsync(ct);
    static GraphExtractor.Sicht.Port Port(System.Text.Json.Nodes.JsonNode? p) =>
        new((string?)p?["key"] ?? "", p?["info"] as System.Text.Json.Nodes.JsonObject ?? new());
    var q = Port(b["port"]);
    var kandidaten = (b["kandidaten"] as System.Text.Json.Nodes.JsonArray ?? []).Select(Port).ToList();
    var verbunden = (b["verbunden"] as System.Text.Json.Nodes.JsonArray ?? []).Select(x => (string?)x ?? "").ToHashSet(StringComparer.Ordinal);
    var u = werkbank.Arbeitsbereich.MitSicht(s => s.Passt(q, kandidaten, verbunden));
    return Results.Json(new { passt = u.Passt, gesperrt = u.Gesperrt.Select(g => new { key = g.Key, regel = g.Regel, text = g.Text }) });
});
// Die statische Kette einer Karte (der eine Fokus): details = eingeklappte Details sind eigene Karten.
app.MapGet("/api/werkbank/kette", async (string karte, bool? details, CancellationToken ct) =>
{
    await werkbank.Arbeitsbereich.LiesAsync(ct);
    return Results.Json(new { karte, ids = werkbank.Arbeitsbereich.MitSicht(s => s.KetteFuer(karte, details == true)) });
});
// Die Ansicht (Positionen, Filter, Akteur-Reihenfolge, 🤖-Knoten) — Schlüssel = Karten-Id; nicht der Code, nicht im Board.
var ansichtDatei = Path.Combine(slnRoot, ".werkbank", "ansicht.json");
app.MapGet("/api/werkbank/ansicht", () => Results.Content(File.Exists(ansichtDatei) ? File.ReadAllText(ansichtDatei) : "{}", "application/json"));
app.MapPost("/api/werkbank/ansicht", (System.Text.Json.Nodes.JsonObject inhalt) =>
{
    Directory.CreateDirectory(Path.GetDirectoryName(ansichtDatei)!);
    File.WriteAllText(ansichtDatei, inhalt.ToJsonString());
    return Results.Json(new { ok = true });
});


// ── CODE-SYNC: Board ⇄ echte .cs-Datei (Decider/Applier-Rümpfe). Anker = aus dem Graphen abgeleitet. ──
// LLM-Code-Blöcke (LLM-Minimalkontext, Konzept im Git-Verlauf bei 861ea7f): Kontexte + Füllen + Übernehmen. Fehlen die Kontexte, erzeugt
// die Werkbank sie beim Start im Hintergrund selbst (kein CLI-Schritt nötig).
// Eine 🤖-Übernahme IST eine Rumpf-Geste (derselbe Schreibweg wie ✎: Verlauf, ↶, Branch-Sperre).
var konsole = new LlmKonsole(slnRoot, werkbank.Arbeitsbereich, werkbank.Gesten);
konsole.ErzeugeKontexteFallsFehlend();
// Neu einlesen: der warme Workspace liest den aktuellen Code (Code = Wahrheit; der Browser merged). Die LLM-Kontexte zieht die Konsole
//   danach im Hintergrund nach (GraphExtractor --kontexte, kalt).
app.MapPost("/api/editor/extract", async (CancellationToken ct) =>
{
    try
    {
        var l = await werkbank.Arbeitsbereich.LiesAsync(ct);
        _ = Task.Run(konsole.Aktualisieren);
        return Results.Json(new { ok = true, meldung = new[] { $"✅ gelesen ({l.Routing.Source}) · Übersetzen {l.Uebersetzen.TotalMilliseconds:0} ms · Lesen {l.Extrahieren.TotalMilliseconds:0} ms" } });
    }
    catch (InvalidOperationException e) { return Results.Json(new { ok = false, grund = e.Message }); }
});

// ── LLM-KONSOLE: einen Code-Block füllen → prüfen → anpassen → übernehmen (LLM-Minimalkontext, Konzept im Git-Verlauf bei 861ea7f). ──
// Anbieter: ausschließlich Claude Code (`claude -p`) mit der Anmeldung dieses Rechners — Abo, keine API-Kosten
// (ein gesetzter ANTHROPIC_API_KEY blockiert den Aufruf). BRACTOR_LLM_MODELL wählt optional das Modell.
app.MapGet("/konsole", () => Results.Content(KonsoleSeite.Html, "text/html"));
app.MapGet("/api/llm/status", () => Results.Json(konsole.Status()));
app.MapGet("/api/llm/slots", () => Results.Json(konsole.Slots()));
app.MapGet("/api/llm/slot", (string id) => Results.Json(konsole.SlotDetail(id), EditorModell.JsonOptionen));
app.MapPost("/api/llm/fuellen", async (JsonElement b, CancellationToken ct) => Results.Json(await konsole.FuellenAsync(new LlmKonsole.FuellAnfrage(
    b.GetProperty("id").GetString()!,
    b.TryGetProperty("auftrag", out var au) ? au.GetString() ?? "" : "",
    b.TryGetProperty("rumpf", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null,
    b.TryGetProperty("anpassung", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : null,
    !b.TryGetProperty("autoReparatur", out var ar) || ar.ValueKind != JsonValueKind.False,
    b.TryGetProperty("maxRunden", out var mr) && mr.TryGetInt32(out var m) ? m : 3), ct)));
// Der EINE Durchlauf am 🤖-Knoten: füllen → prüfen → geprüften Rumpf in die Datei → Generatoren (Laufzeit-Build).
app.MapPost("/api/llm/ausfuehren", async (JsonElement b, CancellationToken ct) => Results.Json(await konsole.AusfuehrenAsync(new LlmKonsole.FuellAnfrage(
    b.GetProperty("id").GetString()!,
    b.TryGetProperty("auftrag", out var au) ? au.GetString() ?? "" : "",
    b.TryGetProperty("rumpf", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null,
    b.TryGetProperty("anpassung", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : null,
    true, b.TryGetProperty("maxRunden", out var mr) && mr.TryGetInt32(out var m) ? m : 3), ct)));
app.MapPost("/api/llm/uebernehmen", async (JsonElement b, CancellationToken ct) => Results.Json(await konsole.UebernehmenAsync(
    b.GetProperty("id").GetString()!, b.GetProperty("rumpf").GetString()!,
    b.TryGetProperty("auftrag", out var a) ? a.GetString() : null,
    b.TryGetProperty("basisHash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null,
    b.TryGetProperty("bauen", out var bau) && bau.ValueKind == JsonValueKind.True, ct)));
app.MapPost("/api/llm/bauen", (JsonElement b) => Results.Json(konsole.Bauen(b.GetProperty("id").GetString()!)));
app.MapPost("/api/llm/aktualisieren", () => Results.Json(konsole.Aktualisieren()));
app.MapGet("/api/llm/protokoll", (string? id, int? max) => Results.Json(konsole.Protokoll(string.IsNullOrEmpty(id) ? null : id, max ?? 300)));

// Der Laufzeit-Host ist ein Kind der Werkbank: endet die Werkbank, endet er mit (sonst hielte ein verwaister Host Ports und Sim-DB).
app.Lifetime.ApplicationStopping.Register(() => werkbank.Host.StoppeAsync().GetAwaiter().GetResult());
app.Lifetime.ApplicationStopping.Register(() => werkbank.Rechnerdienste.StoppeAlleAsync().GetAwaiter().GetResult());
var werkbankJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
app.MapGet("/api/werkbank/zustand", () => Results.Json(werkbank.Zustand(), werkbankJson));
app.MapGet("/api/werkbank/schema", async (CancellationToken ct) =>
{
    // Dienste und Konfig-Records kommen aus dem Code (warmer Workspace) — ohne gelesenes Board bleiben sie freie Abschnitte.
    try { await werkbank.Arbeitsbereich.LiesAsync(ct); } catch (Exception) { }
    var board = werkbank.Arbeitsbereich.BoardJson is { } b ? System.Text.Json.Nodes.JsonNode.Parse(b) as System.Text.Json.Nodes.JsonObject : null;
    return Results.Content(Werkbank.Server.Schema.Umgebung(board).ToJsonString(), "application/json");
});
app.MapGet("/api/werkbank/umgebung/{name}", (string name) => Results.Content(werkbank.Umgebungen.Roh(name).ToJsonString(), "application/json"));
// Umgebungs-Werte sind eine Geste (Verlauf, ↶, Branch-Sperre); die Werte gehören zum Board (Eingänge der Clients, Webhook) — die Geste
//   liest sofort neu.
app.MapPost("/api/werkbank/umgebung/{name}", async (string name, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
{
    var a = await werkbank.Gesten.UmgebungAsync($"Umgebung {name}", werkbank.Umgebungen.RelativeDatei(name), Werkbank.Server.Umgebungen.Text(inhalt), ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name });
    return GestenErgebnis(a);
});
// ── INSTANZEN (docs/04 §4.4): je Umgebung die Instanzen der Graphen — lesen, schreiben und entfernen als Geste; ihr Formular leitet der Server aus dem
//    Board ab (je Knoten Rahmenfelder, Konfig-Felder, Wahl der Technik). Dazu die Projektstruktur, nach der der Editor neue Elemente ablegt.
var instanzen = new Werkbank.Server.Instanzen(slnRoot, werkbank.Umgebungen);
app.MapGet("/api/werkbank/instanzen/{umgebung}", (string umgebung) => Results.Content(instanzen.Liste(umgebung).ToJsonString(), "application/json"));
app.MapPost("/api/werkbank/instanz/{umgebung}/{instanz}", async (string umgebung, string instanz, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
    GestenErgebnis(await werkbank.Gesten.DateiAsync($"Instanz {umgebung}/{instanz}", instanzen.RelativeDatei(umgebung, instanz),
        Werkbank.Server.Instanzen.Text(inhalt), ct)));
app.MapDelete("/api/werkbank/instanz/{umgebung}/{instanz}", async (string umgebung, string instanz, CancellationToken ct) =>
    GestenErgebnis(await werkbank.Gesten.DateiAsync($"Instanz {umgebung}/{instanz} entfernt", instanzen.RelativeDatei(umgebung, instanz), null, ct)));
// ── APP-INSTANZEN (docs/10 E18): je Umgebung apps/<instanz>.json — welche App auf welchem Rechner unter welchem Port läuft, Token und Start;
//    lesen, schreiben und entfernen als Geste (Spalte Rechner der Fläche).
app.MapGet("/api/werkbank/apps/{umgebung}", (string umgebung) =>
    Results.Content(instanzen.Liste(umgebung, Abstractions.Projektstruktur.AppsOrdner).ToJsonString(), "application/json"));
app.MapPost("/api/werkbank/app/{umgebung}/{instanz}", async (string umgebung, string instanz, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
{
    string datei;
    try { datei = instanzen.RelativeDatei(umgebung, instanz, Abstractions.Projektstruktur.AppsOrdner); }
    catch (ArgumentException e) { return Results.Json(new { ok = false, fehler = e.Message }); }
    // Die Felder in ihrer festen Reihenfolge (App, Rechner, Port, Token, Start, Dateien) — die Datei bleibt lesbar, wie auch immer sie entstand.
    var geordnet = new System.Text.Json.Nodes.JsonObject(inhalt.OrderBy(kv => Abstractions.AppInstanzKonfig.Felder.ToList().IndexOf(kv.Key) is var i && i < 0 ? int.MaxValue : i)
        .Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
    var a = await werkbank.Gesten.DateiAsync($"App-Instanz {umgebung}/{instanz}", datei, Werkbank.Server.Instanzen.Text(geordnet), ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name = umgebung });
    return GestenErgebnis(a);
});
app.MapDelete("/api/werkbank/app/{umgebung}/{instanz}", async (string umgebung, string instanz, CancellationToken ct) =>
{
    var a = await werkbank.Gesten.DateiAsync($"App-Instanz {umgebung}/{instanz} entfernt",
        instanzen.RelativeDatei(umgebung, instanz, Abstractions.Projektstruktur.AppsOrdner), null, ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name = umgebung });
    return GestenErgebnis(a);
});
// ── INSTANZEN DER FUNKTIONEN OHNE EINGANG (docs/04 §4.7): je Umgebung funktionen/<instanz>.json — welche Funktion auf welchem Rechner mit welchem
//    Token und welchen Werten läuft; lesen, schreiben und entfernen als Geste (Spalte Rechner der Fläche). Ihr Formular kommt aus der Funktion.
app.MapGet("/api/werkbank/funktionen/{umgebung}", (string umgebung) =>
    Results.Content(instanzen.Liste(umgebung, Abstractions.Projektstruktur.FunktionenOrdner).ToJsonString(), "application/json"));
app.MapPost("/api/werkbank/funktion/{umgebung}/{instanz}", async (string umgebung, string instanz, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
{
    string datei;
    try { datei = instanzen.RelativeDatei(umgebung, instanz, Abstractions.Projektstruktur.FunktionenOrdner); }
    catch (ArgumentException e) { return Results.Json(new { ok = false, fehler = e.Message }); }
    // Die Rahmenfelder in ihrer festen Reihenfolge (Funktion, Rechner, Token, Port, Technik), danach die Werte — die Datei bleibt lesbar.
    var geordnet = new System.Text.Json.Nodes.JsonObject(inhalt
        .OrderBy(kv => Abstractions.FunktionsInstanzKonfig.Rahmenfelder.ToList().IndexOf(kv.Key) is var i && i < 0 ? int.MaxValue : i)
        .Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
    var a = await werkbank.Gesten.DateiAsync($"Funktions-Instanz {umgebung}/{instanz}", datei, Werkbank.Server.Instanzen.Text(geordnet), ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name = umgebung });
    return GestenErgebnis(a);
});
app.MapDelete("/api/werkbank/funktion/{umgebung}/{instanz}", async (string umgebung, string instanz, CancellationToken ct) =>
{
    var a = await werkbank.Gesten.DateiAsync($"Funktions-Instanz {umgebung}/{instanz} entfernt",
        instanzen.RelativeDatei(umgebung, instanz, Abstractions.Projektstruktur.FunktionenOrdner), null, ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name = umgebung });
    return GestenErgebnis(a);
});
app.MapGet("/api/werkbank/funktionsschema", async (string funktion, CancellationToken ct) =>
{
    await werkbank.Arbeitsbereich.LiesAsync(ct);
    try { return Results.Content(Werkbank.Server.Instanzen.FunktionsSchema(werkbank.Arbeitsbereich.Board!, funktion).ToJsonString(), "application/json"); }
    catch (ArgumentException e) { return Results.Json(new { fehler = e.Message }); }
});
app.MapGet("/api/werkbank/instanzschema", async (string graph, CancellationToken ct) =>
{
    await werkbank.Arbeitsbereich.LiesAsync(ct);
    try { return Results.Content(Werkbank.Server.Instanzen.Schema(werkbank.Arbeitsbereich.Board!, graph).ToJsonString(), "application/json"); }
    catch (ArgumentException e) { return Results.Json(new { fehler = e.Message }); }
});
// ── RECHNER UND BACKEND (docs/06 §6.5): der Pool einer Umgebung (Name → Adresse) und die Rechner des Backends in umgebung.json — Gesten der Karten
//    Rechner und Backend der Fläche; was dort steht und welche Befunde es gibt, rechnet die Sicht (flaeche.rechner).
var rechnerpool = new Werkbank.Server.Rechnerpool(werkbank.Umgebungen, instanzen);
async Task<IResult> UmgebungsGeste(string umgebung, string titel, Func<string> text, CancellationToken ct)
{
    string t;
    try { t = text(); }
    catch (ArgumentException e) { return Results.Json(new { ok = false, fehler = e.Message }); }
    var a = await werkbank.Gesten.UmgebungAsync($"{titel} ({umgebung})", werkbank.Umgebungen.RelativeDatei(umgebung), t, ct);
    if (a.Ok) werkbank.Fortschritt.Melde("umgebung", new { name = umgebung });
    return GestenErgebnis(a);
}
app.MapPost("/api/werkbank/rechner/{umgebung}/{name}", (string umgebung, string name, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
    UmgebungsGeste(umgebung, $"Rechner {name}", () => rechnerpool.MitRechner(umgebung, name, (string?)inhalt["Adresse"] ?? ""), ct));
app.MapDelete("/api/werkbank/rechner/{umgebung}/{name}", (string umgebung, string name, CancellationToken ct) =>
    UmgebungsGeste(umgebung, $"Rechner {name} entfernt", () => rechnerpool.OhneRechner(umgebung, name), ct));
app.MapPost("/api/werkbank/backend/{umgebung}", (string umgebung, System.Text.Json.Nodes.JsonObject inhalt, CancellationToken ct) =>
    UmgebungsGeste(umgebung, "Backend", () => rechnerpool.MitBackend(umgebung,
        (inhalt["Rechner"] as System.Text.Json.Nodes.JsonArray ?? []).Select(x => (string?)x ?? "").ToList()), ct));
// Wo welche Umsetzung einer Technik gewählt ist (Instanzen und Eingänge aller Umgebungen) — „gewählt in …“ im Katalog-Modal.
app.MapGet("/api/werkbank/technikwahl", () => Results.Content(instanzen.TechnikWahl().ToJsonString(), "application/json"));
app.MapGet("/api/werkbank/struktur", () => Results.Content(Werkbank.Server.Instanzen.Struktur().ToJsonString(), "application/json"));
app.MapPost("/api/werkbank/aktiv/{name}", (string name) => { werkbank.Aktiv = name; return Results.Json(werkbank.Zustand(), werkbankJson); });
app.MapPost("/api/werkbank/kreislauf", async (bool? zuruecksetzen, CancellationToken ct) =>
{
    try { return Results.Json(await werkbank.KreislaufAsync(zuruecksetzen == true, ct), werkbankJson); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { ok = false, fehler = e.Message }, werkbankJson); }
});
// Befunde des letzten ⟳ (Compiler/Analyzer mit Typ + Member) und Boot-Fehler (mit Karte) — der Editor zeigt sie an der Karte.
// Dazu die Lese-Befunde des aktuellen Boards (warmer Workspace): was das Lesen nicht fassen konnte, steht an seiner Karte.
app.MapGet("/api/werkbank/diagnosen", () => Results.Json(new
{
    // Je Datei gilt der jüngere Stand: was eine Geste seit dem letzten ⟳ berührt hat, zeigt ihre Befunde (warmer Workspace), sonst der Bau.
    diagnosen = GestenUndBau(),
    boot = werkbank.Host.Laeuft || werkbank.Letzter == null ? werkbank.Host.Boot() : werkbank.Letzter.Boot,
}, werkbankJson));
IEnumerable<Werkbank.Server.Diagnose> GestenUndBau()
{
    var (beruehrt, gesten) = werkbank.Gesten.Befunde();
    return (werkbank.Letzter?.Diagnosen ?? []).Where(d => !d.Code.StartsWith("LESEN", StringComparison.Ordinal) && !beruehrt.Contains(d.Datei))
        .Concat(gesten).Concat(werkbank.Arbeitsbereich.Befunde());
}
// Fortschritt als Server-Sent Events (verlierbar; die Wahrheit bleibt /api/werkbank/zustand).
app.MapGet("/api/werkbank/ereignisse", (HttpContext ctx) => werkbank.Fortschritt.SendeAsync(ctx.Response, ctx.RequestAborted));
app.MapGet("/api/werkbank/host/log", (int? max) => Results.Json(werkbank.Host.Log(max ?? 300)));
app.MapGet("/api/werkbank/simdb/staende", async () =>
{
    var u = werkbank.Umgebungen.Aufgeloest(werkbank.Aktiv);
    if (u.Umgebung.Art != Abstractions.UmgebungsArt.Sim) return Results.Json(Array.Empty<object>());
    var proto = Path.Combine(slnRoot, Abstractions.Projektstruktur.Projekt(Abstractions.Projektstruktur.StandardWurzel, Abstractions.Projektstruktur.Rolle.Leitung), Abstractions.Projektstruktur.ProtoDatei);
    try { return Results.Json(await werkbank.Db.StaendeAsync(u, File.Exists(proto) ? await File.ReadAllTextAsync(proto) : null), werkbankJson); }
    catch (Exception e) { return Results.Json(new { fehler = e.Message }, werkbankJson); }
});
app.MapPost("/api/werkbank/simdb/{aktion}", async (string aktion, string? stand, CancellationToken ct) =>
{
    try { return Results.Json(await werkbank.DatenbankAsync(aktion, stand, ct), werkbankJson); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { ok = false, fehler = e.Message }, werkbankJson); }
});
// Die Uhr der Sim-DB (§4.4): der Versatz steht in der Datenbank, nicht in der Umgebungs-Datei; der Host liest ihn bei jedem Zugriff.
app.MapGet("/api/werkbank/uhr", async () =>
{
    var u = werkbank.Umgebungen.Aufgeloest(werkbank.Aktiv);
    try { return Results.Json(new { art = u.Umgebung.Art.ToString(), versatz = (await werkbank.Db.VersatzAsync(u))?.ToString() }); }
    catch (Exception e) { return Results.Json(new { art = u.Umgebung.Art.ToString(), versatz = (string?)null, fehler = e.Message }); }
});
app.MapPost("/api/werkbank/uhr", async (string versatz) =>
{
    try
    {
        await werkbank.Db.SetzeVersatzAsync(werkbank.Umgebungen.Aufgeloest(werkbank.Aktiv), TimeSpan.Parse(versatz, System.Globalization.CultureInfo.InvariantCulture));
        werkbank.Fortschritt.Melde("uhr", new { versatz });
        return Results.Json(new { ok = true, versatz });
    }
    catch (Exception e) { return Results.Json(new { ok = false, fehler = e.Message }); }
});
// ── DURCHSPIELEN (CLAUDE.md W6, P5): nur echte Eingänge — als Akteur (JSON-Eingang des Hosts), Datei in den Pfad eines Eingangs legen,
//   Uhr vorstellen, externe Worker starten (die Clients, die auf Fakten reagieren). Die Formulare kommen aus dem gelesenen Code.
var durchspielen = new Werkbank.Server.Durchspielen(werkbank);
var worker = new Werkbank.Server.Worker(slnRoot, werkbank.Umgebungen.Branch);
app.Lifetime.ApplicationStopping.Register(() => worker.StoppeAlleAsync().GetAwaiter().GetResult());
app.MapGet("/api/werkbank/identitaeten", () => Results.Json(durchspielen.Identitaeten()));
app.MapGet("/api/werkbank/formular", async (string typ, CancellationToken ct) =>
{
    try { await werkbank.Arbeitsbereich.LiesAsync(ct); return Results.Content(durchspielen.Formular(typ).ToJsonString(), "application/json"); }
    catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { return Results.Json(new { fehler = e.Message }, statusCode: 404); }
});
app.MapMethods("/api/werkbank/eingang/{**pfad}", ["GET", "POST"], async (HttpContext ctx, string pfad, CancellationToken ct) =>
{
    string? inhalt = null;
    if (HttpMethods.IsPost(ctx.Request.Method)) using (var r = new StreamReader(ctx.Request.Body)) inhalt = await r.ReadToEndAsync(ct);
    var (status, antwort) = await durchspielen.EingangAsync(ctx.Request.Method, pfad, ctx.Request.Headers["akteur-token"].FirstOrDefault(), inhalt, ct);
    return Results.Content(antwort, "application/json", System.Text.Encoding.UTF8, status);
});
// Eine Dateiwächter-Instanz (funktionen/<instanz>.json): der Pfad, den sie beobachtet, eine Datei hineinlegen.
//   (Eigener Präfix „eingaenge“ — unter „eingang/“ liegt der JSON-Eingang des Hosts.)
app.MapGet("/api/werkbank/eingaenge/{instanz}", (string instanz) =>
    Results.Json(new { instanz, umgebung = werkbank.Aktiv, pfad = durchspielen.EingangsPfad(instanz) }));
app.MapPost("/api/werkbank/eingaenge/{instanz}/datei", async (HttpContext ctx, string instanz, string name, CancellationToken ct) =>
{
    // Bilder dürfen groß sein (TIFF) — die Grenze von Kestrel (30 MB) gilt hier nicht.
    if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } grenze) grenze.MaxRequestBodySize = null;
    try { return Results.Json(await durchspielen.LegeAbAsync(instanz, name, ctx.Request.Body, ct)); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { ok = false, fehler = e.Message }); }
});
app.MapPost("/api/werkbank/uhr/vor", async (string um) =>
{
    try { return Results.Json(await durchspielen.UhrVorAsync(TimeSpan.Parse(um, System.Globalization.CultureInfo.InvariantCulture))); }
    catch (Exception e) { return Results.Json(new { ok = false, fehler = e.Message }); }
});
app.MapGet("/api/werkbank/worker", () =>
{
    try { return Results.Json(new { umgebung = werkbank.Aktiv, worker = worker.Liste(werkbank.Umgebungen.Aufgeloest(werkbank.Aktiv)).Concat(werkbank.Rechnerdienste.Liste()) }); }
    catch (Exception e) { return Results.Json(new { umgebung = werkbank.Aktiv, worker = Array.Empty<object>(), fehler = e.Message }); }
});
app.MapPost("/api/werkbank/worker/{instanz}/start", async (string instanz) =>
{
    try
    {
        var aus = await worker.StarteAsync(instanz, werkbank.Umgebungen.Aufgeloest(werkbank.Aktiv), werkbank.Host.Laeuft);
        werkbank.Fortschritt.Melde("worker", new { instanz });
        return Results.Json(aus);
    }
    catch (Exception e) { return Results.Json(new { ok = false, instanz, fehler = e.Message }); }
});
app.MapPost("/api/werkbank/worker/{instanz}/stopp", async (string instanz) =>
{
    await worker.StoppeAsync(instanz);
    werkbank.Fortschritt.Melde("worker", new { instanz });
    return Results.Json(new { ok = true, instanz });
});
app.MapGet("/api/werkbank/worker/{instanz}/log", (string instanz, int? max) =>
    Results.Json(werkbank.Rechnerdienste.Kennt(instanz) ? werkbank.Rechnerdienste.Log(instanz, max ?? 200) : worker.Log(instanz, max ?? 200)));

// ── SPUR (docs/04 §4.9, P6): der Spiegel folgt dem laufenden Host (SSE + Cursor) und liefert Vorgänge, nummerierte Wege
//   und den Live-Puls fertig aus — der Editor schlägt nur Karten-Ids nach.
var spur = new Werkbank.Server.SpurSpiegel(werkbank);
_ = Task.Run(() => spur.LaufeAsync(app.Lifetime.ApplicationStopping));
app.MapGet("/api/werkbank/spur/puls", async (CancellationToken ct) => Results.Json(await spur.PulsAsync(ct), werkbankJson));
app.MapGet("/api/werkbank/spur/vorgaenge", async (string? quelle, string? akteur, string? aggregat, string? zustand, CancellationToken ct) =>
{
    try { return Results.Json(await spur.VorgaengeAsync(quelle, akteur, aggregat, zustand, ct), werkbankJson); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { laeuft = true, fehler = e.Message, vorgaenge = Array.Empty<object>() }, werkbankJson); }
});
app.MapGet("/api/werkbank/spur/vorgang/{korrelation}", async (string korrelation, CancellationToken ct) =>
{
    try { return Results.Json(await spur.VorgangAsync(korrelation, ct), werkbankJson); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { laeuft = true, korrelation, fehler = e.Message }, werkbankJson); }
});

// Port: 5178, außer die Umgebung weist einen zu (PORT) — z. B. wenn mehrere Editor-Instanzen parallel laufen.
var port = Environment.GetEnvironmentVariable("PORT") ?? "5178";
Console.WriteLine($"\n▶ Werkbank läuft.  Editor: http://localhost:{port}/editor/   LLM-Konsole: http://localhost:{port}/konsole\n");
app.Run($"http://localhost:{port}");

// Wurzelverzeichnis der .sln (für die Code-Sync-Dateipfade).
static string SlnRoot()
{
    var dir = Directory.GetCurrentDirectory();
    for (var i = 0; i < 10 && dir != null; i++)
    {
        if (Directory.GetFiles(dir, "*.sln").Length > 0) return dir;
        dir = Path.GetDirectoryName(dir);
    }
    return Directory.GetCurrentDirectory();
}
