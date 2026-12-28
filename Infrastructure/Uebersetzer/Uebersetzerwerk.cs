using Abstractions;
using Infrastructure.Emit;
using Infrastructure.Funktionen;
using Infrastructure.Testlauf;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Uebersetzer;

/// <summary>Wo eine Übersetzung im Log steht: alles bis zu dieser Sequenz ist übersetzt und entschieden.</summary>
public interface IUebersetzerStand
{
    Task<long> PositionAsync(string uebersetzung, CancellationToken ct);
    Task SetzeAsync(string uebersetzung, long position, CancellationToken ct);
}

/// <summary>
/// „WENN X, DANN Y“ (docs/04 §4.4): eine Übersetzung, die ein EVENT nimmt, liest es aus dem Log — jedes ihres Typs, gleich, wer es ausgelöst hat, in der Reihenfolge des Logs. Je
/// Event: übersetzen, den Command schicken, und erst wenn er entschieden ist (zugestellt oder abgelehnt), rückt die Position vor. Die Command-Id kommt aus Übersetzung und Event: nach einem
/// Absturz geht derselbe Command noch einmal hinaus, und die Inbox des Ziels lässt ihn einmal wirken. Bleibt ein Ausgang unbekannt, bleibt die Position stehen; der nächste Weckruf
/// oder Takt macht dort weiter. Wirft die Übersetzung selbst, kann Warten nicht helfen: das Event wird als Dead-Letter vermerkt und übergangen.
/// </summary>
/// <param name="lies">Eine Seite des Logs hinter einer Position: nur Events, die diese Übersetzung nimmt.</param>
/// <param name="gib">Schickt den Command (an sein Aggregat bzw. den Kopf eines Graphen); true = entschieden.</param>
public sealed class Uebersetzerwerk(UebersetzungPlan plan, IUebersetzerStand stand, Func<long, CancellationToken, Task<PartitionsSeite>> lies,
    Func<ICommand, Guid, Guid, CancellationToken, Task<bool>> gib, Func<EventEnvelope, string, CancellationToken, Task>? vermerke = null, ILogger? logger = null)
{
    // Wie die Batch-Leser mit Bündeln: reicht nichts bis zum Horizont, rückt er meist in Millisekunden nach.
    private const int HorizontVersuche = 10;
    private static readonly TimeSpan HorizontPause = TimeSpan.FromMilliseconds(20);

    /// <summary>Die Command-Id einer Übersetzung: aus ihrem Namen und dem Event (die Stelle unterscheidet Events aus einem geteilten Upcast).</summary>
    public static Guid BefehlsId(string uebersetzung, Guid stream, int version, int stelle) => Herkunft.Ableite($"uebersetzung:{uebersetzung}:{stream:N}:{version}:{stelle}");

    /// <summary>Alles, was hinter der Position steht; liefert die Zahl der übersetzten Events.</summary>
    public async Task<int> LaufAsync(CancellationToken ct)
    {
        var position = await stand.PositionAsync(plan.Name, ct);
        int uebersetzt = 0, gewartet = 0;
        while (!ct.IsCancellationRequested)
        {
            var seite = await lies(position, ct);
            var bereit = seite.Events.Where(e => e.Sequenz <= seite.Gesetzt).ToList();
            if (bereit.Count == 0)
            {
                if (seite.Events.Count == 0 || ++gewartet > HorizontVersuche) return uebersetzt;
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
                    if (!await EinesAsync(e.Event, g.Key, ct)) return uebersetzt;
                    uebersetzt++;
                }
                await stand.SetzeAsync(plan.Name, position = g.Key, ct);
            }
        }
        return uebersetzt;
    }

    private async Task<bool> EinesAsync(EventEnvelope e, long sequenz, CancellationToken ct)
    {
        var wirker = WirkerId.FuerUebersetzung(plan.Name);
        using var spur = Spur.Von(Spur.Ursache(e.AggregateId, e.AggregateVersion), wirker);
        using var akteur = Akteure.AkteurHerkunft.Aus(e.UserId);          // der Akteur der Kette reist mit
        var id = BefehlsId(plan.Name, e.AggregateId, e.AggregateVersion, e.SubIndex);
        var schritt = Mitschrift.Aktuell is { } m && !m.Kennt(id) ? m.Beginne(wirker, null, [m.Event(e.AggregateId, e.AggregateVersion)], null) : 0;
        ICommand befehl;
        try
        {
            befehl = (ICommand)plan.Rechne(e.Payload, new Herkunft(e.AggregateId, e.AggregateVersion, e.CreatedAtUtc, e.UserId, wirker, sequenz));
        }
        catch (Exception x)
        {
            if (schritt > 0) Mitschrift.Aktuell?.Beende(schritt, null, null, [], Ergebnis.Fehler, x.Message);
            logger?.LogError(x, "[Übersetzer] {Uebersetzung}: {Event} {Stream}:{Version} lässt sich nicht übersetzen — übergangen", plan.Name, e.Payload.GetType().Name, e.AggregateId, e.AggregateVersion);
            if (vermerke is not null) await vermerke(e, x.Message, ct);
            return true;
        }
        if (schritt > 0) Mitschrift.Aktuell?.Beende(schritt, null, null, [new Hinaus(befehl, CommandId: id)]);
        return await gib(befehl, id, Guid.TryParse(e.CorrelationId, out var k) ? k : e.AggregateId, ct);
    }
}
