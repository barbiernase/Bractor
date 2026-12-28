using Abstractions;
using Marten;
using Npgsql;

namespace Infrastructure.Vorgaenge;

/// <summary>Welche Vorgänge laufen und an wem: nur zum Finden (wen weckt ein Event, wen der Takt). Was geschah, steht im Verlauf des Vorgangs im Log.</summary>
public interface IVorgangsverzeichnis
{
    /// <summary>Merkt vor, dass mit diesem Event ein Vorgang beginnt; noch einmal dasselbe ändert nichts.</summary>
    Task BeginneAsync(string vorgang, Guid kennung, Guid strom, int version, CancellationToken ct);
    Task<(Guid Strom, int Version)?> AnfangAsync(Guid kennung, CancellationToken ct);
    /// <summary>Das Aggregat ist beteiligt: was dort nach <paramref name="ab"/> geschieht, geht den Vorgang an. Liefert, ab wo es gilt (beim zweiten Mal das vom ersten).</summary>
    Task<int> BeteiligeAsync(Guid kennung, Guid strom, int ab, CancellationToken ct);
    Task<IReadOnlyList<(Guid Strom, int Ab)>> BeteiligteAsync(Guid kennung, CancellationToken ct);
    /// <summary>Die laufenden Vorgänge, an denen dieses Aggregat beteiligt ist.</summary>
    Task<IReadOnlyList<Guid>> HoererAsync(string vorgang, Guid strom, CancellationToken ct);
    Task<IReadOnlyList<Guid>> OffeneAsync(string vorgang, CancellationToken ct);
    Task BeendeAsync(Guid kennung, Vorgangsende ende, CancellationToken ct);
}

/// <summary><c>&lt;schema&gt;.cqrs_vorgang</c> und <c>&lt;schema&gt;.cqrs_vorgang_beteiligt</c>.</summary>
public sealed class Vorgangsverzeichnis(IDocumentStore marten) : IVorgangsverzeichnis
{
    private string V => $"\"{marten.Options.Events.DatabaseSchemaName}\".cqrs_vorgang";
    private string B => $"\"{marten.Options.Events.DatabaseSchemaName}\".cqrs_vorgang_beteiligt";

    public async Task LegeAnAsync(CancellationToken ct) => await LiesAsync($"""
        create table if not exists {V} (kennung uuid primary key, vorgang text not null, strom uuid not null, version int not null, seit timestamptz not null default now(), ende text);
        create index if not exists cqrs_vorgang_offen on {V} (vorgang) where ende is null;
        create table if not exists {B} (kennung uuid not null, strom uuid not null, ab int not null, primary key (strom, kennung));
        create index if not exists cqrs_vorgang_beteiligt_kennung on {B} (kennung);
        """, _ => 0, ct);

    public async Task BeginneAsync(string vorgang, Guid kennung, Guid strom, int version, CancellationToken ct) => await LiesAsync($"""
        with neu as (insert into {V} (kennung, vorgang, strom, version) values ($1, $2, $3, $4) on conflict do nothing)
        insert into {B} (kennung, strom, ab) values ($1, $3, $4) on conflict do nothing
        """, _ => 0, ct, kennung, vorgang, strom, version);

    public async Task<(Guid Strom, int Version)?> AnfangAsync(Guid kennung, CancellationToken ct) =>
        await LiesAsync($"select strom, version from {V} where kennung = $1", r => (r.GetGuid(0), r.GetInt32(1)), ct, kennung) is [var a, ..] ? a : null;

    public async Task<int> BeteiligeAsync(Guid kennung, Guid strom, int ab, CancellationToken ct)
    {
        await LiesAsync($"insert into {B} (kennung, strom, ab) values ($1, $2, $3) on conflict do nothing", _ => 0, ct, kennung, strom, ab);
        return (await LiesAsync($"select ab from {B} where kennung = $1 and strom = $2", r => r.GetInt32(0), ct, kennung, strom))[0];
    }

    public async Task<IReadOnlyList<(Guid Strom, int Ab)>> BeteiligteAsync(Guid kennung, CancellationToken ct) =>
        await LiesAsync($"select strom, ab from {B} where kennung = $1", r => (r.GetGuid(0), r.GetInt32(1)), ct, kennung);

    public async Task<IReadOnlyList<Guid>> HoererAsync(string vorgang, Guid strom, CancellationToken ct) =>
        await LiesAsync($"select v.kennung from {B} b join {V} v using (kennung) where b.strom = $1 and v.vorgang = $2 and v.ende is null", r => r.GetGuid(0), ct, strom, vorgang);

    public async Task<IReadOnlyList<Guid>> OffeneAsync(string vorgang, CancellationToken ct) =>
        await LiesAsync($"select kennung from {V} where vorgang = $1 and ende is null", r => r.GetGuid(0), ct, vorgang);

    public async Task BeendeAsync(Guid kennung, Vorgangsende ende, CancellationToken ct) =>
        await LiesAsync($"update {V} set ende = $2 where kennung = $1 and ende is null", _ => 0, ct, kennung, ende.ToString());

    private async Task<List<T>> LiesAsync<T>(string sql, Func<NpgsqlDataReader, T> zeile, CancellationToken ct, params object[] werte)
    {
        await using var conn = marten.Storage.Database.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var w in werte) cmd.Parameters.Add(new NpgsqlParameter { Value = w });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var l = new List<T>();
        while (await r.ReadAsync(ct)) l.Add(zeile(r));
        return l;
    }
}
