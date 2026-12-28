using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Infrastructure.Wecken;

/// <summary>
/// Die Positionen (<c>&lt;schema&gt;.cqrs_leser</c>). Ein Leser beginnt bei seiner INBETRIEBNAHME: der erste Start, der ihn kennt, legt seine Position ans Ende des Logs — alte Events
/// lösen nichts aus.
/// </summary>
public sealed class LeserStand(IDocumentStore marten) : ILeserStand
{
    private string Schema => marten.Options.Events.DatabaseSchemaName;

    public async Task NimmInBetriebAsync(IReadOnlyList<string> leser, CancellationToken ct)
    {
        await SqlAsync($"create table if not exists \"{Schema}\".cqrs_leser (name text primary key, position bigint not null, seit timestamptz not null default now())", ct);
        await Persistence.MartenEventStore.EventTabellenAsync(marten, ct);
        foreach (var l in leser)
            await SqlAsync($"insert into \"{Schema}\".cqrs_leser (name, position) select $1, coalesce(max(seq_id), 0) from \"{Schema}\".mt_events on conflict (name) do nothing", ct, l);
    }

    public async Task<long> PositionAsync(string leser, CancellationToken ct) =>
        await SqlAsync($"select position from \"{Schema}\".cqrs_leser where name = $1", ct, leser) as long?
        ?? throw new InvalidOperationException($"Der Leser {leser} ist nicht in Betrieb genommen.");

    public Task SetzeAsync(string leser, long position, CancellationToken ct) =>
        // Nie zurück: läuft nach einem Umzug kurz eine zweite Aktivierung, gewinnt die weitere.
        SqlAsync($"update \"{Schema}\".cqrs_leser set position = $2 where name = $1 and position < $2", ct, leser, position);

    private async Task<object?> SqlAsync(string sql, CancellationToken ct, params object[] werte)
    {
        await using var conn = marten.Storage.Database.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var w in werte) cmd.Parameters.Add(new NpgsqlParameter { Value = w });
        return await cmd.ExecuteScalarAsync(ct);
    }
}

public static class LeserStandExtensions
{
    public static void AddLeserStand(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new LeserStand(sp.GetRequiredService<IDocumentStore>()));
        services.TryAddSingleton<ILeserStand>(sp => sp.GetRequiredService<LeserStand>());
    }
}
