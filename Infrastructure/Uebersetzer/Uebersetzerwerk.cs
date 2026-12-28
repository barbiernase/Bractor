using Abstractions;
using Infrastructure.Emit;
using Infrastructure.Funktionen;
using Infrastructure.Testlauf;
using Infrastructure.Wecken;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Uebersetzer;

/// <summary>
/// „WENN X, DANN Y“ (docs/04 §4.4): eine Übersetzung, die ein EVENT nimmt, liest es aus dem Log — jedes ihres Typs, gleich, wer es ausgelöst hat, in der Reihenfolge des Logs. Je
/// Event: übersetzen, den Command schicken, und erst wenn er entschieden ist (zugestellt oder abgelehnt), rückt die Position vor. Die Command-Id kommt aus Übersetzung und Event: nach einem
/// Absturz geht derselbe Command noch einmal hinaus, und die Inbox des Ziels lässt ihn einmal wirken. Bleibt ein Ausgang unbekannt, bleibt die Position stehen; der nächste Weckruf
/// oder Takt macht dort weiter. Wirft die Übersetzung selbst, kann Warten nicht helfen: das Event wird als Dead-Letter vermerkt und übergangen.
/// </summary>
/// <param name="lies">Eine Seite des Logs hinter einer Position: nur Events, die diese Übersetzung nimmt.</param>
/// <param name="gib">Schickt den Command (an sein Aggregat bzw. den Kopf eines Graphen); true = entschieden.</param>
public sealed class Uebersetzerwerk(UebersetzungPlan plan, ILeserStand stand, Func<long, CancellationToken, Task<PartitionsSeite>> lies,
    Func<ICommand, Guid, Guid, CancellationToken, Task<bool>> gib, Func<EventEnvelope, string, CancellationToken, Task>? vermerke = null, ILogger? logger = null)
{
    /// <summary>Die Command-Id einer Übersetzung: aus ihrem Namen und dem Event (die Stelle unterscheidet Events aus einem geteilten Upcast).</summary>
    public static Guid BefehlsId(string uebersetzung, Guid stream, int version, int stelle) => Herkunft.Ableite($"uebersetzung:{uebersetzung}:{stream:N}:{version}:{stelle}");

    /// <summary>Alles, was hinter der Position steht; liefert die Zahl der übersetzten Events.</summary>
    public Task<int> LaufAsync(CancellationToken ct) => new Logleser(plan.Name, stand, lies, EinesAsync).LaufAsync(ct);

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
