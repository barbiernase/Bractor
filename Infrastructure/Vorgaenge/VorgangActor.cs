using System.Text.Json;
using Abstractions;
using Infrastructure.Emit;
using Infrastructure.Komposition;
using Infrastructure.Lebenszyklus;
using Infrastructure.Projections;
using Infrastructure.Umgebung;
using Infrastructure.Wecken;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Proto;
using Proto.Cluster;

namespace Infrastructure.Vorgaenge;

/// <summary>Ein laufender Vorgang als virtueller Cluster-Actor (<c>vorgangslauf-&lt;Name&gt;</c>, Identität = seine Kennung). Geweckt, wenn einer seiner Beteiligten etwas sagte, und vom Takt.</summary>
public sealed class VorgangActor(Func<Guid, Vorgangswerk> baue, string name, ILogger? logger) : RahmenActor(logger, leerlauf: TimeSpan.FromMinutes(2))
{
    public static string Kind(string vorgang) => "vorgangslauf-" + vorgang;
    private Vorgangswerk? _werk;

    protected override Task BehandleAsync(IContext context)
    {
        if (context.Message is not Wake) return Task.CompletedTask;
        if (context.Sender is not null) context.Respond(new WakeAck());
        var kennung = Guid.Parse(context.ClusterIdentity()!.Identity);
        var werk = _werk ??= baue(kennung);
        Wecke(context, async stopp =>
        {
            try { await werk.LaufAsync(stopp); }
            catch (OperationCanceledException) when (stopp.IsCancellationRequested) { }
            catch (Exception ex) { logger?.LogWarning(ex, "[Vorgang] {Name} {Kennung}: Durchlauf gescheitert — der nächste Weckruf oder Takt macht weiter", name, kennung); }
        });
        return Task.CompletedTask;
    }
}

/// <summary>Liest das Log für alle Vorgänge eines Namens: beginnt je Start-Event einen und weckt die, deren Beteiligte etwas sagten.</summary>
public sealed class VorgangsleserActor(Logleser leser, string name, ILogger? logger) : LeserActor(leser.LaufAsync, "Vorgang " + name, logger)
{
    /// <summary>Dasselbe Kind schreibt der WeckplanGenerator in den Weckplan; stimmt es nicht überein, bricht der Start ab.</summary>
    public static string Kind(string vorgang) => "vorgang-" + vorgang;
}

internal sealed class VorgangsleserKind(Vorgangsplan plan) : IClusterKindContributor
{
    private const int Seite = 200;

    public ClusterKind CreateKind(ActorSystem system, IServiceProvider provider)
    {
        var logger = provider.GetService<ILoggerFactory>()?.CreateLogger("Vorgaenge");
        return new ClusterKind(VorgangsleserActor.Kind(plan.Name), Props.FromProducer(() =>
        {
            var (log, verzeichnis, wecker) = (provider.GetRequiredService<IEventStoreRepository>(), provider.GetRequiredService<IVorgangsverzeichnis>(), provider.GetRequiredService<Wecker>());
            var typen = BatchLeser.TypenAus([.. VorgangsExtensions.AusDemLog(plan)]);
            return new VorgangsleserActor(new Logleser(WirkerId.FuerVorgang(plan.Name), provider.GetRequiredService<ILeserStand>(), (ab, ct) => log.ReadPartitionAsync(ab, 0, 1, typen, [], Seite, ct),
                async (e, _, ct) =>
                {
                    var wen = await verzeichnis.HoererAsync(plan.Name, e.AggregateId, ct);
                    if (e.Payload.GetType() == plan.Start)
                    {
                        var kennung = Vorgangswerk.Kennung(plan.Name, e.AggregateId, e.AggregateVersion);
                        await verzeichnis.BeginneAsync(plan.Name, kennung, e.AggregateId, e.AggregateVersion, ct);
                        wen = [.. wen, kennung];
                    }
                    foreach (var k in wen) wecker.Wecke(VorgangActor.Kind(plan.Name), k.ToString());      // darf verloren gehen: der Takt weckt jeden, der noch läuft
                    return true;
                }), plan.Name, logger);
        }));
    }
}

internal sealed class VorgangKind(Vorgangsplan plan, object? werte) : IClusterKindContributor
{
    public ClusterKind CreateKind(ActorSystem system, IServiceProvider provider)
    {
        var logger = provider.GetService<ILoggerFactory>()?.CreateLogger("Vorgaenge");
        return new ClusterKind(VorgangActor.Kind(plan.Name), Props.FromProducer(() =>
        {
            var emitter = new CommandEmitter(new Bote(system.Cluster(), logger), logger);
            return new VorgangActor(kennung => new Vorgangswerk(plan, werte, kennung, provider.GetRequiredService<IEventStoreRepository>(), provider.GetRequiredService<IVorgangsverzeichnis>(),
                emitter.EmitMitAntwortAsync, logger), plan.Name, logger);
        }));
    }
}

/// <summary>Beim Start: Weckplan prüfen, Tabellen anlegen, die Vorgänge in Betrieb nehmen; danach der Takt als Netz für verlorene Weckrufe und Commands ohne Antwort.</summary>
public sealed class VorgangsStart(IReadOnlyList<Vorgangsplan> plaene, LeserStand stand, Vorgangsverzeichnis verzeichnis, Wecker wecker, Konsum konsum, ILogger<VorgangsStart> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken ct)
    {
        foreach (var p in plaene)
            foreach (var e in VorgangsExtensions.AusDemLog(p))
                if (!wecker.Plan.TryGetValue(e, out var ziele) || !ziele.Contains(new Weckziel(VorgangsleserActor.Kind(p.Name), EineAdresse: true)))
                    throw new BootFehler($"Weckplan: der Vorgang {p.Name} hört {e.Name}, steht damit aber nicht im Weckplan (GR-WECKPLAN).", WirkerId.FuerVorgang(p.Name));
        await stand.NimmInBetriebAsync(plaene.Select(p => WirkerId.FuerVorgang(p.Name)).ToList(), ct);
        await verzeichnis.LegeAnAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            for (var pause = TimeSpan.FromSeconds(2); ; pause = konsum.Takt)
            {
                await Task.Delay(pause, ct);
                foreach (var p in plaene)
                {
                    wecker.Wecke(VorgangsleserActor.Kind(p.Name), Weckziel.EinzigeIdentitaet);
                    try { foreach (var k in await verzeichnis.OffeneAsync(p.Name, ct)) wecker.Wecke(VorgangActor.Kind(p.Name), k.ToString()); }
                    catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "[Vorgang] {Name}: Takt gescheitert, der nächste versucht es wieder", p.Name); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}

public static class VorgangsExtensions
{
    /// <summary>Was ein Vorgang aus dem Log hört; Ablehnungen stehen dort nicht.</summary>
    internal static IEnumerable<Type> AusDemLog(Vorgangsplan p) => p.Zeilen.SelectMany(z => z.Wenn).Where(t => !typeof(ITransientEvent).IsAssignableFrom(t)).Distinct();

    /// <param name="werte">Je Vorgang seine Datei der Umgebung (<c>vorgaenge/&lt;Name&gt;.json</c>). Ein Vorgang, der Werte braucht und keine hat, läuft in dieser Umgebung nicht.</param>
    public static IServiceCollection AddVorgaenge(this IServiceCollection services, IReadOnlyDictionary<string, string> werte)
    {
        var laufen = new List<Vorgangsplan>();
        foreach (var p in Anwendung.Aktuell.Vorgaenge)
        {
            if (p.Werte is not null && !werte.ContainsKey(p.Name)) { Console.WriteLine($"[Vorgang] {p.Name} läuft hier nicht: die Umgebung legt seine Werte nicht fest (vorgaenge/{p.Name}.json)."); continue; }
            var w = p.Werte?.Invoke(Lies(p.Name, werte[p.Name]));
            services.AddSingleton<IClusterKindContributor>(new VorgangsleserKind(p));
            services.AddSingleton<IClusterKindContributor>(new VorgangKind(p, w));
            laufen.Add(p);
        }
        if (laufen.Count == 0) return services;
        services.AddLeserStand();
        services.AddSingleton(sp => new Vorgangsverzeichnis(sp.GetRequiredService<IDocumentStore>()));
        services.AddSingleton<IVorgangsverzeichnis>(sp => sp.GetRequiredService<Vorgangsverzeichnis>());
        services.AddHostedService(sp => new VorgangsStart(laufen, sp.GetRequiredService<LeserStand>(), sp.GetRequiredService<Vorgangsverzeichnis>(), sp.GetRequiredService<Wecker>(),
            sp.GetRequiredService<Konsum>(), sp.GetRequiredService<ILogger<VorgangsStart>>()));
        return services;
    }

    /// <summary>Ein Wert aus der Datei, gelesen über den generierten Kontext der Nachrichten (dieselbe Form wie im Command).</summary>
    private static Func<string, Type, object?> Lies(string vorgang, string datei)
    {
        var json = JsonDocument.Parse(datei).RootElement.Clone();
        return (name, typ) =>
        {
            if (!json.TryGetProperty(name, out var w)) throw new BootFehler($"Vorgang {vorgang}: der Wert {name} fehlt in vorgaenge/{vorgang}.json.", WirkerId.FuerVorgang(vorgang));
            try { return w.Deserialize(Anwendung.WireJson.GetTypeInfo(typ) ?? throw new JsonException($"kein Vertrag für {typ.Name}")); }
            catch (JsonException e) { throw new BootFehler($"Vorgang {vorgang}: {name} ist kein {typ.Name} ({e.Message}).", WirkerId.FuerVorgang(vorgang)); }
        };
    }
}
