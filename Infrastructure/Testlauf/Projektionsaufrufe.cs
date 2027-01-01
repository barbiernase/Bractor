using System.Text.Json.Nodes;
using Abstractions;
using Core;

namespace Infrastructure.Testlauf;

/// <summary>
/// Was die Projektion in EINEM Batch tat, je <c>Auf</c> ein Schritt: die gehörten Events und die Zeilen vorher und nachher. Eine Projektion puffert nur; was sie bewirkt, steht erst beim Commit
/// fest, und ein verworfener Batch bewirkt nichts. Darum wird hier gesammelt und erst geschrieben, wenn der Batch gilt (<see cref="Gilt"/>) oder der Stream geparkt wird (<see cref="Scheitert"/>).
/// Die Zeilen kennt nur der Store der Klasse 1 (<see cref="IZeilenzeuge"/>); bei den anderen bleibt der Stand leer.
/// </summary>
public sealed class Projektionsaufrufe(Mitschrift m, IProjektionsZiel ziel)
{
    private sealed class Aufruf(string block, Guid stream, long[] eingang) : IZeilenzeuge
    {
        public string Block => block;
        public Guid Stream => stream;
        public long[] Eingang => eingang;
        public SortedDictionary<string, JsonNode?> Vorher { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, JsonNode?> Nachher { get; } = new(StringComparer.Ordinal);

        public void Sah(string dokument, string id, object? vorher, object? nachher)
        {
            var zeile = dokument + "/" + id;
            Vorher.TryAdd(zeile, Mitschrift.Knoten(vorher));
            Nachher[zeile] = Mitschrift.Knoten(nachher);
        }
    }

    private static readonly AsyncLocal<Projektionsaufrufe?> Laufend = new();
    private readonly List<Aufruf> _aufrufe = new();

    /// <summary>Ruft den Dispatch eines Events so, dass seine <c>Auf</c> sich hier melden.</summary>
    public async Task RufeAsync(Func<Task> dispatch)
    {
        Laufend.Value = this;
        try { await dispatch(); }
        finally
        {
            Laufend.Value = null;
            if (ziel is MartenStore s) s.Zeuge = null;
        }
    }

    /// <summary>Der generierte Dispatch nennt das <c>Auf</c>, das er gleich ruft; außerhalb eines Testlaufs geschieht nichts.</summary>
    /// <param name="weitere">Bei einem Bündel die Stellen seiner Events im Log (das auslösende eingeschlossen), sonst null.</param>
    public static void Beginnt(string block, EventEnvelope e, IReadOnlyList<(Guid Stream, int Version)>? weitere = null)
    {
        if (Mitschrift.Aktuell is not { } m || Laufend.Value is not { } l) return;
        var a = new Aufruf(block, e.AggregateId, (weitere ?? [(e.AggregateId, e.AggregateVersion)]).Select(x => m.Event(x.Stream, x.Version)).ToArray());
        l._aufrufe.Add(a);
        if (l.Ziel is MartenStore s) s.Zeuge = a;
    }

    private IProjektionsZiel Ziel => ziel;

    /// <summary>Der Batch steht in der Datenbank.</summary>
    public void Gilt()
    {
        foreach (var a in _aufrufe) m.Beende(m.Beginne(a.Block, a.Stream, a.Eingang, Zeilen(a.Vorher)), null, Zeilen(a.Nachher), []);
        _aufrufe.Clear();
    }

    /// <summary>Der Stream wird geparkt: das <c>Auf</c>, an dem es lag (das letzte gerufene).</summary>
    public void Scheitert(Guid stream, string fehler)
    {
        if (_aufrufe.LastOrDefault(x => x.Stream == stream) is not { } a) return;
        m.Beende(m.Beginne(a.Block, a.Stream, a.Eingang, null), null, null, [], Ergebnis.Fehler, fehler);
        _aufrufe.Clear();
    }

    private static object? Zeilen(SortedDictionary<string, JsonNode?> z) => z.Count == 0 ? null : z;
}
