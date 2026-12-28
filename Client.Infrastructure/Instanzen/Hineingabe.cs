using Abstractions;
using Infrastructure.Funktionen;
using Microsoft.Extensions.Logging;

namespace Client.Infrastructure.Instanzen;

/// <summary>
/// Das HINEINGEBEN einer Meldung einer Funktion ohne Eingang (docs/04 §4.7) — EIN Weg für den Läufer einer rechnenden Instanz und die Annahme
/// eines Webhooks, beide im Rechnerdienst:
/// <list type="number">
/// <item>Kennung des Elements aus Instanz und Kennung der Meldung (<see cref="Kettenvertrag.Element"/>) — nie aus einer Reihenfolge;</item>
/// <item>übersetzen nach dem Typ der Meldung (alle Übersetzungen, die ihn nehmen — mehrere sind eine Gabel; generierte Tabelle);</item>
/// <item>über die Leitung hineingeben wie eine App, im Namen des Tokens der Instanz (<see cref="Abgabe"/>): ein Command an ein Aggregat mit der Id aus
///   Kennung, Übersetzung und Stelle, ein Command ohne Ziel mit der Id aus Kennung und Stelle; gewartet wird bis zur Quittung.</item>
/// </list>
/// Kehrt es zurück, ist jede Nachricht des Elements durabel. Dasselbe Element (dieselbe Kennung) ergibt dieselben Ids: die Inbox des Ziels bzw. der
/// offene Eingang am Kopf verwirft die Wiederholung. Ursache in der Spur ist das Element (<c>Kennung:0</c>).
/// </summary>
public sealed class Hineingabe(FunktionsInstanz plan, Abgabe abgabe, ILogger? logger = null)
{
    public FunktionsInstanz Plan => plan;

    /// <summary>Steht die Verbindung der Instanz?</summary>
    public bool Verbunden => abgabe.Verbunden;

    /// <summary>
    /// Übersetzt die Meldung und gibt jede Nachricht hinein — kehrt zurück, wenn alle durabel sind, mit der Kennung des Elements; null = keine Übersetzung
    /// nimmt die Meldung (das Element geht nicht hinein). Wirft <see cref="AbgabeUnterbrochen"/>, wenn eine Nachricht nicht durabel wurde.
    /// </summary>
    public async Task<Guid?> GibHineinAsync(IMeldung meldung, CancellationToken ct)
    {
        if (!plan.Uebersetzungen.TryGetValue(meldung.GetType(), out var uebersetzungen))
        {
            logger?.LogWarning("[Instanzen] {Instanz}: keine Übersetzung für {Meldung} — das Element geht nicht hinein", plan.Ort, meldung.GetType().Name);
            return null;
        }
        var kennung = Kettenvertrag.Element(plan.Ort, meldung);
        var ursache = Spur.Ursache(kennung, 0);
        for (var i = 0; i < uebersetzungen.Length; i++)
        {
            var u = uebersetzungen[i];
            (ICommand Command, Guid Id) ab = u.Rechne(meldung, null) switch
            {
                IAggregatCommand c => (c, Kettenvertrag.Befehl(kennung, plan.Ort, i, c)),
                ICommand ohneZiel => (ohneZiel, Herkunft.Ableite($"eingang:{plan.Ort}:{kennung:N}:{i}")),
                var y => throw new InvalidOperationException($"{plan.Ort}: die Übersetzung {u.Name} gab {y.GetType().Name} aus — sie erzeugt einen Command."),
            };
            await abgabe.GibAbAsync(ab.Command, ab.Id, ursache, ct);
        }
        return kennung;
    }
}
