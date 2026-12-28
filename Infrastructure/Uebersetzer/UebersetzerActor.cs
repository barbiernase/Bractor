using Abstractions;
using Infrastructure.Emit;
using Infrastructure.Funktionen;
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

namespace Infrastructure.Uebersetzer;

/// <summary>
/// Der Übersetzer als virtueller Cluster-Actor: je Übersetzung, die ein Event nimmt, ein Kind (<c>uebersetzer-&lt;Name&gt;</c>, Identität <c>0</c>, eine Aktivierung im Cluster). Geweckt vom
/// Wecker am Commit (Weckplan) und vom Takt; höchstens ein Durchlauf zugleich, einer hinterher.
/// </summary>
public sealed class UebersetzerActor(Uebersetzerwerk werk, string name, ILogger? logger = null) : LeserActor(werk.LaufAsync, "Übersetzer " + name, logger)
{
    /// <summary>Dasselbe Kind schreibt der WeckplanGenerator in den Weckplan; stimmt es nicht überein, bricht der Start ab.</summary>
    public static string Kind(string uebersetzung) => "uebersetzer-" + uebersetzung;
}

internal sealed class UebersetzerKind(UebersetzungPlan plan) : IClusterKindContributor
{
    private const int Seite = 200;

    public ClusterKind CreateKind(ActorSystem system, IServiceProvider provider)
    {
        var logger = provider.GetService<ILoggerFactory>()?.CreateLogger("Uebersetzer");
        return new ClusterKind(UebersetzerActor.Kind(plan.Name), Props.FromProducer(() =>
        {
            var emitter = new CommandEmitter(new Bote(system.Cluster(), logger), logger);
            var log = provider.GetRequiredService<IEventStoreRepository>();
            var typen = BatchLeser.TypenAus([plan.Ein]);
            var tot = provider.GetService<IDeadLetterSink>();
            var werk = new Uebersetzerwerk(plan, provider.GetRequiredService<ILeserStand>(),
                (ab, ct) => log.ReadPartitionAsync(ab, 0, 1, typen, [], Seite, ct),
                async (befehl, id, korrelation, ct) => befehl is IAggregatCommand c
                    ? (await emitter.EmitAsync(c, id, korrelation, ct)).IstEntschieden()
                    : await AnKopfAsync(provider, befehl, id, korrelation, ct),
                tot is null ? null : (e, grund, ct) => tot.WriteAsync(new DeadLetter
                {
                    Id = Guid.NewGuid(), Quelle = WirkerId.FuerUebersetzung(plan.Name), CommandType = plan.Aus.Name, AggregateId = e.AggregateId,
                    AggregateType = e.AggregateType, CorrelationId = e.CorrelationId, Grund = grund, Versuche = 1, ErfasstUtc = DateTimeOffset.UtcNow,
                }, ct), logger);
            return new UebersetzerActor(werk, plan.Name, logger);
        }));
    }

    /// <summary>Ein Command ohne Ziel geht an den Kopf eines Graphen: ein offener Eingang mit der Id der Übersetzung, wie bei einem Akteur (JsonEingang).</summary>
    private static async Task<bool> AnKopfAsync(IServiceProvider sp, ICommand befehl, Guid id, Guid korrelation, CancellationToken ct)
    {
        var eingaenge = Eingaenge.Folgenbeilagen.VonAkteur(befehl, sp.GetRequiredService<Verkettung>(), id, ImAuftrag.Akteur, korrelation.ToString());
        if (eingaenge.Count == 0) return false;      // keine Instanz nimmt ihn: die Position bleibt stehen, bis es eine gibt
        await sp.GetRequiredService<Eingaenge.IOffeneEingaenge>().LegeAsync(eingaenge.Select(e => e.Eingang).ToList(), id, ct);
        if (sp.GetService<IFunktionsWege>() is { } wege) Eingaenge.Folgenbeilagen.StelleZu(eingaenge, wege, id);
        return true;
    }
}

/// <summary>Beim Start: Weckplan prüfen, die Übersetzungen in Betrieb nehmen; danach der Takt als Netz für verlorene Weckrufe.</summary>
public sealed class UebersetzerStart(IReadOnlyList<UebersetzungPlan> plaene, LeserStand stand, Wecker wecker, Konsum konsum) : BackgroundService
{
    public override async Task StartAsync(CancellationToken ct)
    {
        foreach (var p in plaene)
            if (!wecker.Plan.TryGetValue(p.Ein, out var ziele) || !ziele.Contains(new Weckziel(UebersetzerActor.Kind(p.Name), EineAdresse: true)))
                throw new BootFehler($"Weckplan: die Übersetzung {p.Name} nimmt {p.Ein.Name}, steht damit aber nicht im Weckplan (GR-WECKPLAN).", "uebersetzung:" + p.Name);
        await stand.NimmInBetriebAsync(plaene.Select(p => p.Name).ToList(), ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            for (var pause = TimeSpan.FromSeconds(2); ; pause = konsum.Takt)
            {
                await Task.Delay(pause, ct);
                foreach (var p in plaene) wecker.Wecke(UebersetzerActor.Kind(p.Name), Weckziel.EinzigeIdentitaet);
            }
        }
        catch (OperationCanceledException) { }
    }
}

public static class UebersetzerExtensions
{
    public static IServiceCollection AddUebersetzer(this IServiceCollection services)
    {
        var plaene = Anwendung.Funktionen.Uebersetzungen.Where(u => typeof(IEvent).IsAssignableFrom(u.Ein)).ToList();
        if (plaene.Count == 0) return services;
        services.AddLeserStand();
        foreach (var p in plaene) services.AddSingleton<IClusterKindContributor>(new UebersetzerKind(p));
        services.AddHostedService(sp => new UebersetzerStart(plaene, sp.GetRequiredService<LeserStand>(), sp.GetRequiredService<Wecker>(), sp.GetRequiredService<Konsum>()));
        return services;
    }
}
