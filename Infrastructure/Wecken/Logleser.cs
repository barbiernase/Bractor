using Abstractions;

namespace Infrastructure.Wecken;

/// <summary>Wo ein Leser im Log steht: alles bis zu dieser Sequenz ist erledigt.</summary>
public interface ILeserStand
{
    Task<long> PositionAsync(string leser, CancellationToken ct);
    Task SetzeAsync(string leser, long position, CancellationToken ct);
}

/// <summary>
/// Liest das Log für einen, der jedes Event seiner Typen genau in dessen Reihenfolge braucht (eine Übersetzung, der Anfang eines Vorgangs). Die Position rückt erst vor, wenn das Event
/// erledigt ist; sagt <paramref name="eines"/> false, bleibt sie stehen, und der nächste Weckruf oder Takt macht dort weiter.
/// </summary>
/// <param name="lies">Eine Seite des Logs hinter einer Position: nur Events der Typen dieses Lesers.</param>
public sealed class Logleser(string name, ILeserStand stand, Func<long, CancellationToken, Task<PartitionsSeite>> lies, Func<EventEnvelope, long, CancellationToken, Task<bool>> eines)
{
    // Wie die Batch-Leser mit Bündeln: reicht nichts bis zum Horizont, rückt er meist in Millisekunden nach.
    private const int HorizontVersuche = 10;
    private static readonly TimeSpan HorizontPause = TimeSpan.FromMilliseconds(20);

    /// <summary>Alles, was hinter der Position steht; liefert die Zahl der erledigten Events.</summary>
    public async Task<int> LaufAsync(CancellationToken ct)
    {
        var position = await stand.PositionAsync(name, ct);
        int erledigt = 0, gewartet = 0;
        while (!ct.IsCancellationRequested)
        {
            var seite = await lies(position, ct);
            var bereit = seite.Events.Where(e => e.Sequenz <= seite.Gesetzt).ToList();
            if (bereit.Count == 0)
            {
                if (seite.Events.Count == 0 || ++gewartet > HorizontVersuche) return erledigt;
                await Task.Delay(HorizontPause, ct);
                continue;
            }
            gewartet = 0;
            // Ist die Seite voll, kann ihre letzte Sequenz angeschnitten sein (ein geteilter Upcast): sie kommt mit der nächsten Seite ganz.
            var letzte = bereit[^1].Sequenz;
            if (seite.Voll && bereit[0].Sequenz != letzte) bereit.RemoveAll(e => e.Sequenz == letzte);
            foreach (var g in bereit.GroupBy(e => e.Sequenz))
            {
                foreach (var e in g)
                {
                    if (!await eines(e.Event, g.Key, ct)) return erledigt;
                    erledigt++;
                }
                await stand.SetzeAsync(name, position = g.Key, ct);
            }
        }
        return erledigt;
    }
}
