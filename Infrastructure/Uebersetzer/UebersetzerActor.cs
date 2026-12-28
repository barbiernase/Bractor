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
using Npgsql;
using Proto;
using Proto.Cluster;

namespace Infrastructure.Uebersetzer;

/// <summary>
/// Der Übersetzer als virtueller Cluster-Actor: je Übersetzung, die ein Event nimmt, ein Kind (<c>uebersetzer-&lt;Name&gt;</c>, Identität <c>0</c>, eine Aktivierung im Cluster). Geweckt vom
/// Wecker am Commit (Weckplan) und vom Takt; höchstens ein Durchlauf zugleich, einer hinterher.
/// </summary>
public sealed class UebersetzerActor(Uebersetzerwerk werk, string name, ILogger? logger = null) : RahmenActor(logger)
{
    /// <summary>Dasselbe Kind schreibt der WeckplanGenerator in den Weckplan; stimmt es nicht überein, bricht der Start ab.</summary>
    public static string Kind(string uebersetzung) => "uebersetzer-" + uebersetzung;

    protected override Task BehandleAsync(IContext context)
    {
        if (context.Message is Wake)
        {
            if (context.Sender is not null) context.Respond(new WakeAck());
            Wecke(context, async stopp =>
            {
                try { await werk.LaufAsync(stopp); }
                catch (OperationCanceledException) when (stopp.IsCancellationRequested) { }
                catch (Exception ex) { logger?.LogWarning(ex, "[Übersetzer] {Name}: Durchlauf gescheitert — der nächste Weckruf oder Takt macht weiter", name); }
            });
        }
        return Task.CompletedTask;
    }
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
            var werk = new Uebersetzerwerk(plan, provider.GetRequiredService<IUebersetzerStand>(),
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

/// <summary>
/// Die Positionen (<c>&lt;schema&gt;.cqrs_uebersetzer</c>). Eine Übersetzung beginnt bei ihrer INBETRIEBNAHME: der erste Start, der sie kennt, legt ihre Position ans Ende des Logs — alte Events
/// lösen nichts aus.
/// </summary>
public sealed class UebersetzerStand(IDocumentStore marten) : IUebersetzerStand
{
    private string Schema => marten.Options.Events.DatabaseSchemaName;

    public async Task NimmInBetriebAsync(IReadOnlyList<string> uebersetzungen, CancellationToken ct)
    {
        await SqlAsync($"create table if not exists \"{Schema}\".cqrs_uebersetzer (name text primary key, position bigint not null, seit timestamptz not null default now())", ct);
        await Persistence.MartenEventStore.EventTabellenAsync(marten, ct);
        foreach (var u in uebersetzungen)
            await SqlAsync($"insert into \"{Schema}\".cqrs_uebersetzer (name, position) select $1, coalesce(max(seq_id), 0) from \"{Schema}\".mt_events on conflict (name) do nothing", ct, u);
    }

    public async Task<long> PositionAsync(string uebersetzung, CancellationToken ct) =>
        await SqlAsync($"select position from \"{Schema}\".cqrs_uebersetzer where name = $1", ct, uebersetzung) as long?
        ?? throw new InvalidOperationException($"Die Übersetzung {uebersetzung} ist nicht in Betrieb genommen.");

    public Task SetzeAsync(string uebersetzung, long position, CancellationToken ct) =>
        // Nie zurück: läuft nach einem Umzug kurz eine zweite Aktivierung, gewinnt die weitere.
        SqlAsync($"update \"{Schema}\".cqrs_uebersetzer set position = $2 where name = $1 and position < $2", ct, uebersetzung, position);

    private async Task<object?> SqlAsync(string sql, CancellationToken ct, params object[] werte)
    {
        await using var conn = marten.Storage.Database.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var w in werte) cmd.Parameters.Add(new NpgsqlParameter { Value = w });
        return await cmd.ExecuteScalarAsync(ct);
    }
}

/// <summary>Beim Start: Weckplan prüfen, die Übersetzungen in Betrieb nehmen; danach der Takt als Netz für verlorene Weckrufe.</summary>
public sealed class UebersetzerStart(IReadOnlyList<UebersetzungPlan> plaene, UebersetzerStand stand, Wecker wecker, Konsum konsum) : BackgroundService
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
        services.AddSingleton(sp => new UebersetzerStand(sp.GetRequiredService<IDocumentStore>()));
        services.AddSingleton<IUebersetzerStand>(sp => sp.GetRequiredService<UebersetzerStand>());
        foreach (var p in plaene) services.AddSingleton<IClusterKindContributor>(new UebersetzerKind(p));
        services.AddHostedService(sp => new UebersetzerStart(plaene, sp.GetRequiredService<UebersetzerStand>(), sp.GetRequiredService<Wecker>(), sp.GetRequiredService<Konsum>()));
        return services;
    }
}
