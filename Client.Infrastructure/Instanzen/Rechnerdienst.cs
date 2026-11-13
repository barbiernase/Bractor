using System.Text.Json;
using Abstractions;
using Client.Infrastructure.Connection;
using Cqrs.Leitung;
using Infrastructure.Akteure;
using Infrastructure.Funktionen;
using Infrastructure.Komposition;
using Infrastructure.Umgebung;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Client.Infrastructure.Instanzen;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// DER RECHNERDIENST (docs/04 §4.7, docs/06 §6.5): ein Prozess des Frameworks je Rechner (Host.Rechner, `--umgebung <u> --rechner <r>`).
// Er nimmt aus der Umgebung die Instanzen der Funktionen ohne Eingang auf seinem Rechner und lässt sie laufen: je rechnender Instanz ein Läufer, je
// annehmender eine Annahme auf dem Port der Instanz. Hineingegeben wird über die LEITUNG wie von jeder App — mit dem Token der Instanz, mit abgeleiteten
// Ids, bis zur Quittung; auch auf einem Rechner des Backends. Kein Marten, kein Cluster: was eine Instanz meldet, steht nicht im Log, und das Framework
// sichert für sie nichts.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Der LAUF der Instanzen eines Rechners (in-process prüfbar): je Instanz eine Verbindung (ihr Token, ohne App-Vertrag — befugt ist, was die Akteure des
/// Tokens dürfen), darauf ein <see cref="Laeufer"/> bzw. die <see cref="Annahmen"/>. Bricht die Verbindung ab, endet der Läufer, die Instanz verbindet neu
/// und beginnt von vorn — was erneut gemeldet wird, verwirft das Backend.
/// </summary>
public sealed class Instanzenlauf(FunktionsInstanzen instanzen, IServiceProvider dienste, INutzlastTabelle nutzlast, Annahmen? annahmen = null,
    ILoggerFactory? logs = null, TimeSpan? antwortfrist = null)
{
    /// <summary>So lange wartet eine Instanz, bevor sie nach einer Unterbrechung neu verbindet.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly ILogger? _logger = logs?.CreateLogger("Instanzen");

    /// <summary>Die Läufer der laufenden Verbindungen (Instanz → Läufer) — für Prüfstände und das Log.</summary>
    public IReadOnlyDictionary<string, Laeufer> Laeufer => _laeufer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Laeufer> _laeufer = new(StringComparer.Ordinal);

    /// <summary>Läuft, bis <paramref name="ct"/> endet: je Instanz eine Verbindung zu <paramref name="adresse"/> (gRPC des Backends).</summary>
    public Task LaufeAsync(string adresse, CancellationToken ct) => Task.WhenAll(instanzen.Alle.Select(i => InstanzAsync(i, adresse, ct)));

    private async Task InstanzAsync(FunktionsInstanz plan, string adresse, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var proxy = new GrpcProxy(nutzlast) { AkteurToken = plan.Token is { Length: > 0 } t ? t : null };
                await proxy.ConnectAsync(adresse, null, null, ct);
                _logger?.LogInformation("[Instanzen] {Instanz} ({Funktion} für {Akteur}) verbunden mit {Adresse}", plan.Name, plan.Art.Name, plan.Akteur, adresse);
                await using var abgabe = new Abgabe(proxy, antwortfrist, _logger);
                annahmen?.Setze(plan.Name, p => new Hineingabe(p, abgabe, _logger));
                using var lauf = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task laeuft = Task.CompletedTask;
                if (!plan.Annahme)
                {
                    var l = new Laeufer(plan, dienste, new Hineingabe(plan, abgabe, _logger), _logger);
                    _laeufer[plan.Ort] = l;
                    laeuft = l.LaufeAsync(lauf.Token);
                }
                while (!ct.IsCancellationRequested && proxy.IsConnected)
                    try { await Task.Delay(Pause, ct); } catch (OperationCanceledException) { }
                annahmen?.Setze(plan.Name, null);
                await lauf.CancelAsync();
                await laeuft;
                if (!ct.IsCancellationRequested) _logger?.LogWarning("[Instanzen] {Instanz}: Verbindung unterbrochen — neu verbinden", plan.Name);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                annahmen?.Setze(plan.Name, null);
                _logger?.LogWarning("[Instanzen] {Instanz}: keine Verbindung zu {Adresse} ({Grund}) — neu nach {Pause}", plan.Name, adresse,
                    e.GetBaseException().Message, Pause);
            }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(Pause, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}

/// <summary>Der Rechnerdienst als Prozess: <c>Host.Rechner --umgebung &lt;u&gt; --rechner &lt;r&gt;</c> (bzw. <c>CQRS_UMGEBUNG</c>, <c>CQRS_RECHNER</c>).</summary>
public static class Rechnerdienst
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Lädt die Umgebung, nimmt die Instanzen der Funktionen ohne Eingang auf diesem Rechner, prüft sie (<see cref="FunktionsInstanzen.Aus"/>), bindet
    /// ihre Werte und ihre Technik, nimmt auf den Ports der annehmenden Instanzen an und lässt die übrigen laufen, bis der Prozess endet. Ohne Instanzen
    /// auf diesem Rechner endet er gleich.
    /// </summary>
    public static async Task<int> LaufeAsync(string[] args, IAnwendung anwendung)
    {
        WebApplication app;
        Instanzenlauf lauf;
        string adresse;
        UmgebungKonfig u;
        try
        {
            var builder = WebApplication.CreateBuilder(args);
            var name = UmgebungLader.NameAus(args)
                       ?? throw new BootFehler($"Keine Umgebung angegeben: {UmgebungLader.Argument} <name> oder {UmgebungLader.Variable}.", "host:Umgebung");
            u = UmgebungLader.Lade(builder.Configuration, name, args);
            Anwendung.Setze(anwendung);
            if (!u.Rechner.ContainsKey(u.DieserRechner))
                throw new BootFehler($"Dieser Rechnerdienst läuft als Rechner {u.DieserRechner} ({Rechnerregeln.Argument} bzw. {Rechnerregeln.Variable}) — den gibt "
                    + $"es im Pool nicht (Rechner: {string.Join(", ", u.Rechner.Keys)}).", Rechnerregeln.Karte(u.DieserRechner));
            var hier = u.Funktionen.Where(f => f.Value.Rechner == u.DieserRechner).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            var tokens = CqrsUmgebungExtensions.Tokens(builder.Configuration.GetSection(UmgebungsAbschnitte.Identitaeten));
            var eingaenge = FunktionsInstanzen.Aus(hier, anwendung.Funktionen.Bausteine, new Uebersetzungen(anwendung.Funktionen.Uebersetzungen),
                anwendung.Akteure.Rechte, tokens);
            if (eingaenge.Alle.Count == 0)
            {
                Console.WriteLine($"[Rechnerdienst] {u.DieserRechner} in {u.Umgebung.Name}: keine Funktions-Instanzen auf diesem Rechner — Ende.");
                return 0;
            }
            if (anwendung.Nutzlast is not { } nutzlast)
                throw new BootFehler("Die Anwendung hat keine Leitung (Nutzlast) — der Rechnerdienst gibt über die Leitung hinein.", "host:Umgebung");
            builder.Services.BindeTechnik(GraphInstanzen.Keine, eingaenge);
            var annahmen = new Annahmen();
            foreach (var e in eingaenge.Annehmende) annahmen.Nimm(e);
            // Auf einem Rechner mit Adresse localhost nur lokal, sonst auf allen Schnittstellen; ohne Annahme auf keinem festen Port.
            var lokal = u.Adresse(u.DieserRechner) is "localhost" or "127.0.0.1";
            builder.WebHost.UseUrls(annahmen.Ports.Count == 0 ? ["http://127.0.0.1:0"]
                : annahmen.Ports.Select(p => lokal ? $"http://localhost:{p}" : $"http://*:{p}").ToArray());
            app = builder.Build();
            app.MapPost(Annahmevertrag.Route + "/{**pfad}", async (HttpContext http, string? pfad, CancellationToken ct) =>
            {
                using var leser = new StreamReader(http.Request.Body);
                var inhalt = await leser.ReadToEndAsync(ct);
                var a = await annahmen.NimmAsync(pfad ?? "", http.Connection.LocalPort, http.Request.Headers[Annahmevertrag.SchluesselKopf].FirstOrDefault(),
                    http.Request.Headers[Annahmevertrag.KennungKopf].FirstOrDefault(), inhalt, ct);
                return Results.Json(a.Ok ? new { ok = true, kennung = a.Kennung, element = a.Element } : (object)new { ok = false, kennung = a.Kennung, fehler = a.Fehler },
                    Json, statusCode: a.Status);
            });
            app.MapGet("/health", () => Results.Text("ok"));
            adresse = u.GrpcAdresse();
            lauf = new Instanzenlauf(eingaenge, app.Services, nutzlast, annahmen, app.Services.GetService<ILoggerFactory>());
            Console.WriteLine($"[Rechnerdienst] {u.DieserRechner} in {u.Umgebung.Name} → {adresse}: "
                + string.Join(", ", eingaenge.Alle.Select(e => e.Ort + " (" + e.Art.Name + (e.Annahme ? $", nimmt an :{e.Port}{Annahmevertrag.Route}/{e.Pfad}" : "")
                    + ")")));
        }
        catch (Exception e) { CqrsBoot.Melde(e); throw; }
        await app.StartAsync();
        await lauf.LaufeAsync(adresse, app.Lifetime.ApplicationStopping);
        await app.WaitForShutdownAsync();
        return 0;
    }
}
