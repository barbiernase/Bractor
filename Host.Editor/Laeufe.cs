using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Abstractions;
using Infrastructure.Testlauf;
using Modellbau;
using Npgsql;

namespace Host.Editor;

/// <summary>
/// Die Testläufe: je Lauf ein Ordner (seine Umgebung, das Protokoll des Hosts) und eine Datenbank gleichen Namens. Ein Lauf läuft immer aus dem Stand, mit dem er entstand (<see cref="Bau"/>).
/// Es läuft höchstens ein Host zugleich.
/// </summary>
public sealed partial class Laeufe(string ablage, Bau bau)
{
    public sealed class Unbekannt(string lauf) : Exception($"Den Testlauf {lauf} gibt es nicht.");
    private sealed record Lauf(Process Prozess, int Port, StreamWriter Protokoll);

    [GeneratedRegex(@"^testlauf_\d+$")] private static partial Regex Name();
    private static readonly string Verbindung = Environment.GetEnvironmentVariable("TESTLAUF_VERBINDUNG") ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres";
    private const string Rechner = "testrechner", Schema = "es";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly ConcurrentDictionary<string, Lauf> _hosts = new();
    private readonly SemaphoreSlim _einer = new(1);

    /// <summary>Nur Namen dieser Form erreichen je eine Datenbank oder einen Ordner.</summary>
    private string Ordner(string lauf) => Name().IsMatch(lauf) && Directory.Exists(Path.Combine(ablage, lauf)) ? Path.Combine(ablage, lauf) : throw new Unbekannt(lauf);
    private static int Nummer(string lauf) => int.Parse(lauf["testlauf_".Length..]);

    public IEnumerable<object> Alle() => !Directory.Exists(ablage) ? [] : Directory.GetDirectories(ablage).Select(d => Path.GetFileName(d)!).Where(n => Name().IsMatch(n))
        .OrderByDescending(Nummer).Select(n => new { name = n, laeuft = _hosts.ContainsKey(n), stand = Stand(n), umgebung = Umgebung(n), seit = Directory.GetCreationTimeUtc(Path.Combine(ablage, n)) });

    private string? Merkzettel(string lauf, string datei) => Path.Combine(ablage, lauf, datei) is var p && File.Exists(p) ? File.ReadAllText(p) : null;
    private string? Stand(string lauf) => Merkzettel(lauf, "stand");
    private string? Umgebung(string lauf) => Merkzettel(lauf, "umgebung");
    /// <summary>Die Stände, die noch ein Lauf braucht.</summary>
    public IReadOnlySet<string> Staende() => Directory.Exists(ablage) ? Directory.GetDirectories(ablage).Select(d => Stand(Path.GetFileName(d)!)).OfType<string>().ToHashSet() : new HashSet<string>();

    /// <param name="umgebung">Die Umgebung des Modells, deren Werte gelten (Vorgänge); null = keine.</param>
    public async Task<object> NeuAsync(string? umgebung, CancellationToken ct)
    {
        await _einer.WaitAsync(ct);
        try
        {
            var stand = bau.AktuellerStand ?? throw new InvalidOperationException("Es gibt noch keinen gebauten Stand: erst das Modell schicken (POST /modell).");
            Directory.CreateDirectory(ablage);
            var da = Directory.GetDirectories(ablage).Select(d => Path.GetFileName(d)!).Concat(await DatenbankenAsync(ct)).Where(n => Name().IsMatch(n)).Select(Nummer);
            var lauf = $"testlauf_{da.DefaultIfEmpty(0).Max() + 1}";
            await SchreibeUmgebungAsync(Path.Combine(ablage, lauf), lauf, bau.Akteure(stand).Keys, ct);
            await File.WriteAllTextAsync(Path.Combine(ablage, lauf, "stand"), stand, ct);
            if (umgebung is not null) await File.WriteAllTextAsync(Path.Combine(ablage, lauf, "umgebung"), umgebung, ct);
            var w = bau.Laufwerte(stand, umgebung ?? "");
            foreach (var (ordner, dateien) in new[] { ("vorgaenge", w.Vorgaenge), ("graphen", w.Graphen) })
                foreach (var (name, inhalt) in dateien)
                    await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(ablage, lauf, ordner)).FullName, name + ".json"), inhalt.ToJsonString(new() { WriteIndented = true }), ct);
            await StarteAsync(lauf, ct);
            return new { name = lauf, umgebung };
        }
        finally { _einer.Release(); }
    }

    public async Task<JsonNode> SchickeAsync(string lauf, JsonObject n, CancellationToken ct)
    {
        var host = await HostAsync(lauf, ct);
        var weg = bau.Fragen(Stand(lauf) ?? "").Contains(n["typ"]?.GetValue<string>() ?? "") ? "query" : "command";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://localhost:{host.Port}/eingang/{weg}")
        {
            Content = new StringContent(new JsonObject { ["typ"] = n["typ"]?.DeepClone(), ["daten"] = n["felder"]?.DeepClone() ?? new JsonObject() }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("akteur-token", Token(n["wer"]?.GetValue<string>() ?? ""));
        using var res = await Http.SendAsync(req, ct);
        var antwort = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        await RuheAsync(lauf, ct);
        return antwort;
    }

    public async Task UhrVorAsync(string lauf, TimeSpan um, CancellationToken ct)
    {
        await HostAsync(lauf, ct);
        await SqlAsync(lauf, $"update \"{Schema}\".uhr set versatz = versatz + $1 where id = 1", ct, um);
        await Task.Delay(TimeSpan.FromSeconds(2.5), ct);          // die Uhr des Hosts sieht jede Sekunde nach
        await RuheAsync(lauf, ct);
    }

    public async Task<string> LiesAsync(string lauf, CancellationToken ct)
    {
        Ordner(lauf);
        if (_hosts.TryGetValue(lauf, out var h) && !h.Prozess.HasExited) return await Http.GetStringAsync($"http://localhost:{h.Port}/einblick/aufzeichnung", ct);
        var u = new UmgebungKonfig();
        u.EventStore.Verbindung = Verbindung; u.EventStore.Datenbank = lauf; u.EventStore.Schema = Schema;
        return await MitschriftSchreiber.LiesAsync(u, ct);
    }

    public async Task LoescheAsync(string lauf, CancellationToken ct)
    {
        var ordner = Ordner(lauf);
        await _einer.WaitAsync(ct);
        try
        {
            await BeendeAsync(lauf);
            NpgsqlConnection.ClearAllPools();          // der Name kommt wieder: keine Verbindung zur alten Datenbank behalten
            await SqlAsync("postgres", $"drop database if exists \"{lauf}\" with (force)", ct);
            // Stores der Klasse 2 und 3 legen ihre Dateien neben die Datenbank (StoreOrte); auch sie gehören zum Lauf.
            if (Path.Combine(Path.GetTempPath(), "cqrs-stores", $"{lauf}_{Schema}") is var dateien && Directory.Exists(dateien)) Directory.Delete(dateien, recursive: true);
            Directory.Delete(ordner, recursive: true);
        }
        finally { _einer.Release(); }
    }

    public async Task BeendeAlleAsync() { foreach (var l in _hosts.Keys) await BeendeAsync(l); }

    /// <summary>Der Host des Laufs; ein ruhender wird wieder gestartet (seine Datenbank ist noch da).</summary>
    private async Task<Lauf> HostAsync(string lauf, CancellationToken ct)
    {
        Ordner(lauf);
        if (_hosts.TryGetValue(lauf, out var h) && !h.Prozess.HasExited) return h;
        await _einer.WaitAsync(ct);
        try { return _hosts.TryGetValue(lauf, out h) && !h.Prozess.HasExited ? h : await StarteAsync(lauf, ct); }
        finally { _einer.Release(); }
    }

    /// <summary>Ruhe: eine halbe Sekunde lang kam nichts dazu. Eine Beobachtung, kein Beweis; ein Block, der länger rechnet, schreibt danach weiter mit.</summary>
    private static async Task RuheAsync(string lauf, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection($"{Verbindung};Database={lauf}");
        await conn.OpenAsync(ct);
        long zuletzt = -1;
        for (int still = 0, i = 0; still < 3 && i < 100; i++)
        {
            await using var cmd = new NpgsqlCommand($"select (select coalesce(max(nr), 0) from \"{Schema}\".nachricht) + (select coalesce(max(nr), 0) from \"{Schema}\".schritt)", conn);
            var jetzt = (long)(await cmd.ExecuteScalarAsync(ct))!;
            still = jetzt == zuletzt ? still + 1 : 0;
            zuletzt = jetzt;
            await Task.Delay(150, ct);
        }
    }

    private async Task<Lauf> StarteAsync(string lauf, CancellationToken ct)
    {
        await BeendeAlleAsync();
        var dll = bau.Host(Stand(lauf) ?? "");
        if (!File.Exists(dll)) throw new InvalidOperationException($"{lauf} stammt aus einem Stand, den es nicht mehr gibt; ansehen geht, weiterlaufen nicht.");
        var port = FreierPort();
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" --umgebung {lauf}")
        {
            WorkingDirectory = Path.GetDirectoryName(dll)!, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.Environment["CQRS_UMGEBUNGEN"] = ablage;
        psi.Environment["Transport__GrpcPort"] = FreierPort().ToString();
        psi.Environment["Transport__EinblickPort"] = port.ToString();
        psi.Environment[Rechnerregeln.Variable] = Rechner;
        var log = new StreamWriter(Path.Combine(ablage, lauf, "host.log"), append: true, Encoding.UTF8) { AutoFlush = true };
        var p = Process.Start(psi)!;
        void Schreibe(string? z) { if (z != null) lock (log) log.WriteLine(z); }
        p.OutputDataReceived += (_, e) => Schreibe(e.Data);
        p.ErrorDataReceived += (_, e) => Schreibe(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var h = _hosts[lauf] = new Lauf(p, port, log);
        for (var sw = Stopwatch.StartNew(); sw.Elapsed < TimeSpan.FromSeconds(60); await Task.Delay(100, ct))
        {
            if (p.HasExited) { _hosts.TryRemove(lauf, out _); throw new InvalidOperationException($"Der Host von {lauf} endete beim Start: {string.Join(" · ", File.ReadLines(Path.Combine(ablage, lauf, "host.log")).TakeLast(3))}"); }
            try { if ((await Http.GetAsync($"http://localhost:{port}/health", ct)).IsSuccessStatusCode) return h; }
            catch (HttpRequestException) { }
        }
        await BeendeAsync(lauf);
        throw new TimeoutException($"Der Host von {lauf} war nach 60 s nicht bereit.");
    }

    private async Task BeendeAsync(string lauf)
    {
        if (!_hosts.TryRemove(lauf, out var h)) return;
        if (!h.Prozess.HasExited)
        {
            using (var k = Process.Start("kill", $"-TERM {h.Prozess.Id}")) await k.WaitForExitAsync();
            using var frist = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await h.Prozess.WaitForExitAsync(frist.Token); } catch (OperationCanceledException) { h.Prozess.Kill(entireProcessTree: true); }
        }
        lock (h.Protokoll) h.Protokoll.Dispose();
    }

    private static string Token(string akteur) => "als-" + akteur;

    /// <summary>Die Umgebung des Laufs: Art Sim (der Host legt die Datenbank selbst an, die Uhr lässt sich vorstellen), Mitschrift an, je Akteur ein Token.</summary>
    private static async Task SchreibeUmgebungAsync(string ordner, string lauf, IEnumerable<string> akteure, CancellationToken ct)
    {
        Directory.CreateDirectory(ordner);
        var json = new JsonObject
        {
            ["Umgebung"] = new JsonObject { ["Name"] = lauf, ["Art"] = "Sim", ["Mitschrift"] = true },
            ["EventStore"] = new JsonObject { ["Betrieb"] = "Vorhanden", ["Verbindung"] = Verbindung, ["Datenbank"] = lauf, ["Schema"] = Schema },
            ["Cluster"] = new JsonObject { ["Name"] = lauf },
            ["Rechner"] = new JsonObject { [Rechner] = new JsonObject { ["Adresse"] = "localhost" } },
            ["Backend"] = new JsonObject { ["Rechner"] = new JsonArray(Rechner) },
            ["Transport"] = new JsonObject { ["GrpcPort"] = 0, ["EinblickPort"] = 0, ["JsonEingang"] = true },
            ["Identitaeten"] = new JsonObject { ["Tokens"] = new JsonObject(akteure.Select(a => KeyValuePair.Create(Token(a), (JsonNode?)a))) },
        };
        await File.WriteAllTextAsync(Path.Combine(ordner, "umgebung.json"), json.ToJsonString(new() { WriteIndented = true }), ct);
    }

    private static async Task<List<string>> DatenbankenAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection($"{Verbindung};Database=postgres");
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("select datname from pg_database where datname ~ '^testlauf_[0-9]+$'", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var l = new List<string>();
        while (await r.ReadAsync(ct)) l.Add(r.GetString(0));
        return l;
    }

    private static async Task SqlAsync(string datenbank, string sql, CancellationToken ct, params object[] werte)
    {
        await using var conn = new NpgsqlConnection($"{Verbindung};Database={datenbank}");
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var w in werte) cmd.Parameters.Add(new NpgsqlParameter { Value = w });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static int FreierPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
