// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// TESTLAUF-DIENST: `--port <p> --ablage <ordner>`. Ein Testlauf ist ein echter Host (Host.Grpc) mit eigener Datenbank `testlauf_<n>` und eigener Umgebung (Art Sim,
// Mitschrift an). Der Dienst startet ihn, reicht Nachrichten als Akteur hinein (JSON-Eingang) und gibt die Aufzeichnung heraus. Er rechnet nichts und deutet nichts.
//
//   GET    /testlaeufe                      die Läufe, der jüngste zuerst
//   GET    /testlaeufe/akteure              wer was hineingeben darf (aus der Anwendung)
//   POST   /testlaeufe                      ein neuer Lauf mit leerer Datenbank
//   POST   /testlaeufe/{lauf}/nachricht     { wer, typ, felder } — kommt zurück, wenn der Lauf ruht
//   POST   /testlaeufe/{lauf}/uhr           { um: "06:00:00" } — was dabei fällig wird, geschieht
//   GET    /testlaeufe/{lauf}/aufzeichnung  { nachrichten, schritte }; auch, wenn sein Host nicht läuft
//   DELETE /testlaeufe/{lauf}               Host beenden, Datenbank und Ordner löschen
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

using System.Text.Json;
using System.Text.Json.Nodes;
using Host.Testlauf;

string? Wert(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{Wert("--port") ?? "5290"}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
var laeufe = new Laeufe(Path.GetFullPath(Wert("--ablage") ?? Path.Combine(Path.GetTempPath(), "bractor-testlaeufe")));
app.Lifetime.ApplicationStopping.Register(() => laeufe.BeendeAlleAsync().GetAwaiter().GetResult());

var g = app.MapGroup("/testlaeufe");
g.AddEndpointFilter(async (c, weiter) =>
{
    try { return await weiter(c); }
    catch (Laeufe.Unbekannt e) { return Results.Json(new { ok = false, fehler = e.Message }, statusCode: 404); }
    catch (Exception e) when (e is not OperationCanceledException) { return Results.Json(new { ok = false, fehler = e.Message }, statusCode: 500); }
});
g.MapGet("", () => Results.Json(laeufe.Alle()));
g.MapGet("/akteure", () => Results.Json(Laeufe.Akteure()));
g.MapPost("", async (CancellationToken ct) => Results.Json(await laeufe.NeuAsync(ct)));
g.MapPost("/{lauf}/nachricht", async (string lauf, JsonObject n, CancellationToken ct) => Results.Json(await laeufe.SchickeAsync(lauf, n, ct)));
g.MapPost("/{lauf}/uhr", async (string lauf, JsonObject u, CancellationToken ct) =>
{
    await laeufe.UhrVorAsync(lauf, TimeSpan.Parse(u["um"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), ct);
    return Results.Json(new { ok = true });
});
g.MapGet("/{lauf}/aufzeichnung", async (string lauf, CancellationToken ct) => Results.Content(await laeufe.LiesAsync(lauf, ct), "application/json"));
g.MapDelete("/{lauf}", async (string lauf, CancellationToken ct) => { await laeufe.LoescheAsync(lauf, ct); return Results.Json(new { ok = true }); });

await app.RunAsync();
