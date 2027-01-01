using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Abstractions;
using Infrastructure.Komposition;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Infrastructure.Testlauf;

// DIE MITSCHRIFT EINES TESTLAUFS: jede Nachricht und jeder Aufruf eines Blocks, vollständig und mit Stand, in der Datenbank des Laufs. Der Bractor-editor spielt sie ab wie
// ein Debugger; das Backend hält nie an. Nur in Umgebungen der Art Sim mit `Umgebung:Mitschrift`. Anders als die Hinweise der Spur (SpurHinweise) geht hier nichts verloren.

/// <summary><c>Wert</c>: was zwischen den Knoten eines Graphen fließt (docs/04 §4.4b).</summary>
public enum Nachrichtenart { Command, Event, Hinweis, Frist, Frage, Antwort, Wert }

/// <summary><c>Offen</c> bleibt stehen, wenn der Prozess mitten im Block endete.</summary>
public enum Ergebnis { Offen, Fertig, Doppelt, Fehler }

/// <summary>Was ein Block hinausgibt; ein Event mit seiner Version im Log, ein Command mit seiner Id (daran erkennt ihn der nächste Block), eine Ablehnung mit der des abgelehnten.</summary>
public readonly record struct Hinaus(object Nachricht, long? Version = null, Guid? CommandId = null);

/// <summary>
/// Um jeden Aufruf eines Blocks <see cref="Beginne"/> und <see cref="Beende"/>. Nummern und JSON entstehen sofort (der Stand ändert sich danach), geschrieben wird dahinter:
/// So steht jede Ursache vor ihrer Wirkung, und der Lauf wartet nicht auf die Datenbank. Wer liest, wartet mit <see cref="LeereAsync"/>, bis alles steht.
/// </summary>
public sealed class Mitschrift
{
    /// <summary>Null = es wird nicht mitgeschrieben (Prod, Tests, Sim ohne Schalter).</summary>
    public static Mitschrift? Aktuell { get; private set; }
    internal static void Verbinde(Mitschrift? m) => Aktuell = m;

    internal abstract record Zeile;
    internal sealed record NeueNachricht(long Nr, Nachrichtenart Art, string Typ, string Felder, long? AusSchritt, string? Von, Guid? Strom, long? Version, TimeSpan? Nach) : Zeile;
    internal sealed record Anfang(long Nr, string Block, Guid? Exemplar, long[] Eingang, string? Vorher, DateTimeOffset Zeit) : Zeile;
    internal sealed record Ende(long Nr, string? Nachher, Ergebnis Ergebnis, string? Fehler) : Zeile;
    internal sealed record Marke(TaskCompletionSource Da) : Zeile;

    private readonly Channel<Zeile> _zeilen = Channel.CreateUnbounded<Zeile>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, long> _commands = new(), _ablehnungen = new();
    private readonly ConcurrentDictionary<(Guid, long), long> _events = new();
    private readonly ConcurrentDictionary<object, long> _fragen = new(ReferenceEqualityComparer.Instance);
    private long _nachricht, _schritt;

    internal Mitschrift(long nachricht, long schritt) { _nachricht = nachricht; _schritt = schritt; }
    internal ChannelReader<Zeile> Zeilen => _zeilen.Reader;

    /// <summary>Die Nummer eines Commands. Hat ihn kein mitgeschriebener Block hinausgegeben, kam er von draußen; dann steht dabei, wer ihn schickte.</summary>
    public long Command(CommandEnvelope env)
    {
        if (_commands.TryGetValue(env.CommandId, out var nr)) return nr;
        nr = Neu(env.Payload, null, env.Wirker ?? (string.IsNullOrEmpty(env.UserId) ? "unbekannt" : WirkerId.FuerAkteur(env.UserId)), null, null);
        return _commands.GetOrAdd(env.CommandId, nr);
    }

    /// <summary>Die Nummer eines Commands ohne Ziel (am Kopf eines Graphen); kennt ihn keiner, kam er von draußen.</summary>
    public long VonDraussen(Guid id, object command, string? akteur) =>
        _commands.TryGetValue(id, out var nr) ? nr : _commands.GetOrAdd(id, Neu(command, null, string.IsNullOrEmpty(akteur) ? "unbekannt" : WirkerId.FuerAkteur(akteur), null, null));

    /// <summary>Diese Frage stellt ein Akteur; wer sie beantwortet, findet sie an ihr selbst wieder (eine Query hat keine Kennung).</summary>
    public void Gefragt(IQuery frage, string? akteur) => _fragen[frage] = Neu(frage, null, string.IsNullOrEmpty(akteur) ? "unbekannt" : WirkerId.FuerAkteur(akteur), null, null);

    /// <summary>Beantwortet eine Frage und schreibt es mit; außerhalb eines Testlaufs wird nur beantwortet.</summary>
    /// <param name="stand">Der Stand, aus dem die Antwort kommt (ein Aggregat); ein Reader hat keinen.</param>
    public static async Task<IQueryResponse> BeantworteAsync(string block, IQuery frage, Func<Task<IQueryResponse>> antworte, Guid? exemplar = null, Func<object?>? stand = null)
    {
        if (Aktuell is not { } m) return await antworte();
        if (!m._fragen.TryRemove(frage, out var nr)) nr = m.Neu(frage, null, "unbekannt", null, null);
        var schritt = m.Beginne(block, exemplar, [nr], stand?.Invoke());
        try
        {
            var antwort = await antworte();
            m.Beende(schritt, null, stand?.Invoke(), [new Hinaus(antwort)]);
            return antwort;
        }
        catch (Exception e)
        {
            m.Beende(schritt, null, stand?.Invoke(), [], Ergebnis.Fehler, e.Message);
            throw;
        }
    }

    /// <summary>Unter dieser Kennung reist dieselbe Nachricht weiter (der Eingang eines Graphen hat seine eigene).</summary>
    public void Gleich(Guid id, long nr) => _commands.TryAdd(id, nr);

    /// <summary>Ging dieser Command schon einmal hinaus? Eine Wiederholung nach unbekanntem Ausgang ist kein neuer Schritt.</summary>
    public bool Kennt(Guid commandId) => _commands.ContainsKey(commandId);

    /// <summary>Die Nummer eines Events nach seiner Stelle im Log; 0, wenn es vor der Mitschrift entstand.</summary>
    public long Event(Guid strom, long version) => _events.GetValueOrDefault((strom, version));

    /// <summary>Die Nummer der Ablehnung dieses Commands; 0, wenn keine mitgeschrieben ist.</summary>
    public long Ablehnung(Guid commandId) => _ablehnungen.GetValueOrDefault(commandId);

    public long Beginne(string block, Guid? exemplar, long[] eingang, object? stand)
    {
        var nr = Interlocked.Increment(ref _schritt);
        _zeilen.Writer.TryWrite(new Anfang(nr, block, exemplar, eingang, Json(stand), DateTimeOffset.UtcNow));
        return nr;
    }

    /// <returns>Die Nummern der Nachrichten, in der Reihenfolge von <paramref name="hinaus"/>.</returns>
    public long[] Beende(long schritt, Guid? strom, object? stand, IReadOnlyList<Hinaus> hinaus, Ergebnis ergebnis = Ergebnis.Fertig, string? fehler = null)
    {
        var nummern = new List<long>();
        foreach (var h in hinaus)
        {
            var nr = Neu(h.Nachricht, schritt, null, h.Version is null ? null : strom, h.Version);
            nummern.Add(nr);
            if (h.Version is { } v && strom is { } s) _events[(s, v)] = nr;
            if (h.CommandId is { } id) (h.Nachricht is ITransientEvent ? _ablehnungen : _commands)[id] = nr;
        }
        _zeilen.Writer.TryWrite(new Ende(schritt, Json(stand), ergebnis, fehler));
        return [.. nummern];
    }

    private long Neu(object nachricht, long? aus, string? von, Guid? strom, long? version)
    {
        var nr = Interlocked.Increment(ref _nachricht);
        var (inhalt, art, nach) = nachricht switch
        {
            FristGesetzt f => ((object)f.Befehl, Nachrichtenart.Frist, (TimeSpan?)f.Nach),
            ITransientEvent => (nachricht, Nachrichtenart.Hinweis, null),
            IEvent => (nachricht, Nachrichtenart.Event, null),
            IQuery => (nachricht, Nachrichtenart.Frage, null),
            IQueryResponse => (nachricht, Nachrichtenart.Antwort, null),
            IMessagePayload => (nachricht, Nachrichtenart.Command, null),
            _ => (nachricht, Nachrichtenart.Wert, null),
        };
        _zeilen.Writer.TryWrite(new NeueNachricht(nr, art, inhalt.GetType().Name, Json(inhalt)!, aus, von, strom, version, nach));
        return nr;
    }

    /// <summary>Kehrt zurück, wenn alles bis hierher in der Datenbank steht.</summary>
    public Task LeereAsync(CancellationToken ct)
    {
        var da = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _zeilen.Writer.TryWrite(new Marke(da));
        return da.Task.WaitAsync(ct);
    }

    // Nachrichten über den generierten Wire-Kontext; Stände stehen dort nicht, für sie gilt derselbe Rückfall wie bei den Snapshots (nur im Testlauf).
    internal static JsonNode? Knoten(object? wert) => Json(wert) is { } t ? JsonNode.Parse(t) : null;
    private static JsonSerializerOptions? _optionen;
    private static string? Json(object? wert)
    {
        if (wert is null) return null;
        _optionen ??= new JsonSerializerOptions(Anwendung.WireJson.Options) { TypeInfoResolver = JsonTypeInfoResolver.Combine(Anwendung.WireJson, new DefaultJsonTypeInfoResolver()) };
        try { return JsonSerializer.Serialize(wert, wert.GetType(), _optionen); }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return JsonSerializer.Serialize(new Dictionary<string, string> { ["nicht_aufgezeichnet"] = wert.GetType().Name, ["weil"] = e.Message });
        }
    }
}

/// <summary>Legt die zwei Tabellen an und schreibt, was die <see cref="Mitschrift"/> sammelt. Scheitert die Datenbank, wird derselbe Stoß wiederholt — verworfen wird nichts.</summary>
public sealed class MitschriftSchreiber(UmgebungKonfig umgebung) : BackgroundService
{
    private Mitschrift? _m;
    private string Schema => umgebung.EventStore.Schema;

    public override async Task StartAsync(CancellationToken ct)
    {
        await using var conn = await OeffneAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            create table if not exists "{Schema}".nachricht (
              nr bigint primary key, art text not null, typ text not null, felder jsonb not null, aus_schritt bigint, von text,
              strom uuid, version bigint, nach interval, check ((aus_schritt is null) = (von is not null)));
            create table if not exists "{Schema}".schritt (
              nr bigint primary key, block text not null, exemplar uuid, eingang bigint[] not null, vorher jsonb, nachher jsonb,
              ergebnis text not null default 'Offen', fehler text, zeit timestamptz not null);
            select (select coalesce(max(nr), 0) from "{Schema}".nachricht), (select coalesce(max(nr), 0) from "{Schema}".schritt);
            """;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            _m = new Mitschrift(r.GetInt64(0), r.GetInt64(1));
        }
        Mitschrift.Verbinde(_m);
        await base.StartAsync(ct);
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        Mitschrift.Verbinde(null);
        if (_m is not null) await _m.LeereAsync(ct);
        await base.StopAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var stoss = new List<Mitschrift.Zeile>();
        while (await _m!.Zeilen.WaitToReadAsync(ct))
        {
            stoss.Clear();
            while (stoss.Count < 1_000 && _m.Zeilen.TryRead(out var z)) stoss.Add(z);
            while (true)
            {
                try { await SchreibeAsync(stoss, ct); break; }
                catch (NpgsqlException e) when (!ct.IsCancellationRequested)
                {
                    Console.WriteLine($"[Mitschrift] {stoss.Count} Zeilen noch nicht geschrieben: {e.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            foreach (var marke in stoss.OfType<Mitschrift.Marke>()) marke.Da.TrySetResult();
        }
    }

    private async Task SchreibeAsync(List<Mitschrift.Zeile> zeilen, CancellationToken ct)
    {
        await using var conn = await OeffneAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var batch = new NpgsqlBatch(conn, tx);
        foreach (var z in zeilen)
        {
            var c = z switch
            {
                Mitschrift.NeueNachricht n => Befehl($"insert into \"{Schema}\".nachricht values ($1, $2, $3, $4::jsonb, $5, $6, $7, $8, $9)",
                    n.Nr, n.Art.ToString(), n.Typ, n.Felder, n.AusSchritt, n.Von, n.Strom, n.Version, n.Nach),
                Mitschrift.Anfang a => Befehl($"insert into \"{Schema}\".schritt (nr, block, exemplar, eingang, vorher, zeit) values ($1, $2, $3, $4, $5::jsonb, $6)",
                    a.Nr, a.Block, a.Exemplar, a.Eingang, a.Vorher, a.Zeit),
                Mitschrift.Ende e => Befehl($"update \"{Schema}\".schritt set nachher = $2::jsonb, ergebnis = $3, fehler = $4 where nr = $1", e.Nr, e.Nachher, e.Ergebnis.ToString(), e.Fehler),
                _ => null,
            };
            if (c is not null) batch.BatchCommands.Add(c);
        }
        if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        static NpgsqlBatchCommand Befehl(string sql, params object?[] werte)
        {
            var c = new NpgsqlBatchCommand(sql);
            foreach (var w in werte) c.Parameters.Add(new NpgsqlParameter { Value = w ?? DBNull.Value });
            return c;
        }
    }

    private Task<NpgsqlConnection> OeffneAsync(CancellationToken ct) => OeffneAsync(umgebung, ct);
    private static async Task<NpgsqlConnection> OeffneAsync(UmgebungKonfig u, CancellationToken ct)
    {
        var conn = new NpgsqlConnection(Umgebung.UmgebungLader.Verbindung(u.EventStore));
        await conn.OpenAsync(ct);
        return conn;
    }

    /// <summary>Die ganze Aufzeichnung als JSON (<c>/einblick/aufzeichnung</c>): <c>{ nachrichten: […], schritte: […] }</c>, je nach Nummer.</summary>
    public static async Task<string> LiesAsync(UmgebungKonfig u, CancellationToken ct)
    {
        if (Mitschrift.Aktuell is { } m) await m.LeereAsync(ct);
        await using var conn = await OeffneAsync(u, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select json_build_object(
              'nachrichten', (select coalesce(json_agg(n order by n.nr), '[]') from "{u.EventStore.Schema}".nachricht n),
              'schritte', (select coalesce(json_agg(s order by s.nr), '[]') from "{u.EventStore.Schema}".schritt s))::text
            """;
        return (string)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
