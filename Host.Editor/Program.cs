// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// DIE SEITE DES BRACTOR-EDITORS: `--port <p> --ablage <ordner> [--solution <ordner>]`, nur auf diesem Rechner. Der Editor schickt sein Modell als JSON und Nachrichten für Testläufe; er
// kennt kein C#. Aus dem Modell entsteht in zwei Stufen Code: hier die API (Modellbau), beim Bauen das Übrige (Analyzer und Generatoren der Solution).
//
//   GET    /modell                          das zuletzt geschickte Modell; 404, solange es keines gibt. Kopf ETag: seine Fassung; mit If-None-Match 304, wenn sie noch gilt
//   POST   /modell                          das ganze Modell → { ok, neu, sekunden, stand, geaendert, unbekannt, fehler }. Mit If-Match: 409, wenn inzwischen ein anderes Gerät schrieb
//
//   GET    /testlaeufe                      die Läufe, der jüngste zuerst, je mit seinem Stand
//   GET    /testlaeufe/akteure              wer was hineingeben darf (im aktuellen Stand)
//   POST   /testlaeufe                      { umgebung } — ein neuer Lauf mit leerer Datenbank, aus dem aktuellen Stand, mit den Werten dieser Umgebung des Modells
//   POST   /testlaeufe/{lauf}/nachricht     { wer, typ, felder } — kommt zurück, wenn der Lauf ruht
//   POST   /testlaeufe/{lauf}/uhr           { um: "06:00:00" } — was dabei fällig wird, geschieht
//   GET    /testlaeufe/{lauf}/aufzeichnung  { nachrichten, schritte }; auch, wenn sein Host nicht läuft
//   DELETE /testlaeufe/{lauf}               Host beenden, Datenbank und Ordner löschen
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Host.Editor;
using Modellbau;

string? Wert(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
string Solution()
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "CqrsSolution.sln"))) return d.FullName;
    throw new InvalidOperationException("--solution fehlt");
}
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{Wert("--port") ?? "5290"}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
var ablage = Path.GetFullPath(Wert("--ablage") ?? Path.Combine(Path.GetTempPath(), "bractor-editor"));
var bau = new Bau(Path.GetFullPath(Wert("--solution") ?? Solution()), ablage);
var laeufe = new Laeufe(Path.Combine(ablage, "laeufe"), bau);
app.Lifetime.ApplicationStopping.Register(() => laeufe.BeendeAlleAsync().GetAwaiter().GetResult());
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

app.Use(async (http, weiter) =>
{
    try { await weiter(http); }
    catch (Laeufe.Unbekannt e) { await Results.Json(new { ok = false, fehler = e.Message }, statusCode: 404).ExecuteAsync(http); }
    catch (Exception e) when (e is not OperationCanceledException) { await Results.Json(new { ok = false, fehler = e.Message }, statusCode: 500).ExecuteAsync(http); }
});

static string Marke(string modell) => $"\"{Bau.Fassung(modell)}\"";
app.MapGet("/modell", (HttpContext http) =>
{
    if (bau.Modell is not { } m) return Results.Json(new { ok = false, fehler = "Noch kein Modell." }, statusCode: 404);
    var marke = Marke(m);
    http.Response.Headers.ETag = marke;
    return http.Request.Headers.IfNoneMatch.FirstOrDefault() == marke ? Results.StatusCode(304) : Results.Content(m, "application/json");
});
app.MapPost("/modell", async (HttpContext http) =>
{
    var m = await new StreamReader(http.Request.Body, Encoding.UTF8).ReadToEndAsync();
    var e = await bau.BaueAsync(m, http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"'), laeufe.Staende(), CancellationToken.None);      // ein abgebrochener Aufruf (Handy aus) bricht den Bau nicht ab
    if (e is null) return Results.Json(new { ok = false, fehler = "Das Modell wurde inzwischen auf einem anderen Gerät geändert." }, statusCode: 409);
    http.Response.Headers.ETag = Marke(m);
    return Results.Json(e, json);
});

var g = app.MapGroup("/testlaeufe");
g.MapGet("", () => Results.Json(laeufe.Alle()));
g.MapGet("/akteure", () => Results.Json(bau.AktuellerStand is { } s ? bau.Akteure(s) : new Dictionary<string, string[]>()));
g.MapPost("", async (JsonObject? n, CancellationToken ct) => Results.Json(await laeufe.NeuAsync(n?["umgebung"]?.GetValue<string>(), ct)));
g.MapPost("/{lauf}/nachricht", async (string lauf, JsonObject n, CancellationToken ct) => Results.Json(await laeufe.SchickeAsync(lauf, n, ct)));
g.MapPost("/{lauf}/uhr", async (string lauf, JsonObject u, CancellationToken ct) =>
{
    await laeufe.UhrVorAsync(lauf, TimeSpan.Parse(u["um"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), ct);
    return Results.Json(new { ok = true });
});
g.MapGet("/{lauf}/aufzeichnung", async (string lauf, CancellationToken ct) => Results.Content(await laeufe.LiesAsync(lauf, ct), "application/json"));
g.MapDelete("/{lauf}", async (string lauf, CancellationToken ct) => { await laeufe.LoescheAsync(lauf, ct); return Results.Json(new { ok = true }); });

await app.RunAsync();
