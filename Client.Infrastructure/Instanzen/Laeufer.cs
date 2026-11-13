using Abstractions;
using Infrastructure.Funktionen;
using Microsoft.Extensions.Logging;

namespace Client.Infrastructure.Instanzen;

/// <summary>
/// Der LÄUFER der Instanz einer Funktion ohne Eingang im Rechnerdienst (docs/04 §4.7): er aktiviert die Funktion (Konfig-Werte und Technik-Wahl
/// aus der Instanz, <see cref="FunktionsAktivierung"/>) und ruft ihr <c>Auf</c> ohne Nachricht. Je Meldung gibt er über die <see cref="Hineingabe"/> hinein und
/// wartet auf die Quittung, dann nimmt er die nächste — einen Gegendruck darüber hinaus gibt es nicht; was im Backend wartet, hält der offene Eingang am
/// Kopf. Endet das <c>Auf</c> oder wirft es (auch weil die Verbindung fehlt), beginnt er nach einer Pause mit einer frischen Aktivierung neu; was die
/// Funktion dann noch einmal meldet, trägt dieselbe Kennung, und das Backend verwirft es. Das Framework sichert für die Instanz nichts.
/// </summary>
public sealed class Laeufer(FunktionsInstanz plan, IServiceProvider dienste, Hineingabe hinein, ILogger? logger = null)
{
    /// <summary>So lange wartet der Läufer, bevor er nach einem Ende der Rechnung neu beginnt.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>Wie viele Elemente dieser Läufer hineingab (seit seinem Start).</summary>
    public long Hineingegeben { get; private set; }

    /// <summary>Lauscht, bis <paramref name="ct"/> endet; endet ein Lauf, beginnt der nächste nach einer Pause.</summary>
    public async Task LaufeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RechneAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(e is AbgabeUnterbrochen ? null : e, "[Instanzen] {Instanz}: die Rechnung endete ({Grund}) — neu nach {Pause}", plan.Ort,
                    e.GetBaseException().Message, Pause);
            }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(Pause, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RechneAsync(CancellationToken ct)
    {
        await using var a = new FunktionsAktivierung(dienste, plan.Art.Baue!, name: plan.Art.Name, knoten: plan.Kontext);
        await a.BeginneAsync();
        var herkunft = new Herkunft(Guid.Empty, 0, DateTimeOffset.UtcNow, plan.Akteur, WirkerId.FuerEingang(plan.Name));
        await foreach (var x in plan.Art.Rechne!(a.Umsetzung, plan.Art.Selbst!.Value, [], herkunft, null, ct).WithCancellation(ct))
        {
            if (x is not IMeldung meldung)
                throw new InvalidOperationException($"{plan.Ort}: {plan.Art.Name} meldete {x.GetType().Name} — eine Funktion ohne Eingang meldet Meldungen (IMeldung).");
            if (await hinein.GibHineinAsync(meldung, ct) is not null) Hineingegeben++;
        }
    }
}
