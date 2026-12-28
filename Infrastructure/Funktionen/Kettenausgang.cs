using Abstractions;
using Infrastructure.Emit;

namespace Infrastructure.Funktionen;

/// <summary>
/// Wie ein Schritt einer Kette etwas hinausbringt: einen Command an ein Aggregat (bis er entschieden ist), einen ohne Ziel an den Kopf der Instanz, die ihn nimmt (bis ihre Kette fertig ist), einen
/// Hinweis verlierbar. Dieselben Wege für einen Knoten mit Nachrichten (<see cref="FunktionsKindActor"/>) und für einen Lauf (<see cref="LaufKindActor"/>).
/// </summary>
public sealed class Kettenausgang(IFunktionsWege wege, Verkettung koepfe, Func<IAggregatCommand, Guid, Guid, CancellationToken, Task<EmitAntwort>> sende, Action<HinweisZustellen>? hinweise, TimeSpan frist)
{
    /// <summary>So oft wird ein unbekannter Ausgang (Command ohne Antwort, fremder Kopf „später“) versucht, bevor der Aufruf scheitert.</summary>
    public const int Versuche = 8;

    public async Task<EmitAntwort> SendeAsync(string ort, IAggregatCommand c, Guid id, KettenKontext k, CancellationToken ct)
    {
        var korrelation = Guid.TryParse(k.Korrelation, out var g) ? g : k.Kopf;
        for (var versuch = 1; ; versuch++)
        {
            var antwort = await sende(c, id, korrelation, ct);
            if (antwort.Ausgang.IstEntschieden()) return antwort;
            if (versuch >= Versuche)
                throw new InvalidOperationException($"{ort}: Command {c.GetType().Name} an {c.Ziel} bleibt nach {versuch} Versuchen unbekannt.");
            await Task.Delay(Pause(versuch), ct);
        }
    }

    /// <summary>An den Kopf der Instanz, die ihn nimmt (Entscheidung 2: genau ein Empfänger); gewartet wird in <paramref name="warten"/>, bis ihre Kette fertig ist.</summary>
    public void ZuFremdemKopf(string ort, ICommand weiter, Guid ausgabe, KettenKontext k, List<Task> warten, CancellationToken ct)
    {
        if (koepfe.Hoerer(weiter.GetType()) is not { Count: > 0 } instanzen)
            throw new InvalidOperationException($"{ort}: {weiter.GetType().Name} nimmt kein Knoten des Graphen und keine Instanz am Kopf (fehlt eine Instanz in der Umgebung?)");
        // Kennung aus Ausgabe und Instanz, die Herkunft der Kette reist mit.
        foreach (var instanz in instanzen)
            warten.Add(ReicheWeiterAsync(ort, new EingangZustellen(Eingangsvertrag.Eingang(ausgabe, instanz), instanz, weiter, Eingangsart.Kette, k.Stream, k.Version, k.Zeit, k.Akteur, k.Korrelation, k.Ursache), ct));
    }

    /// <summary>Nur an die Akteure draußen, die ihn hören (über die Verteiler); Funktionen hören keine Hinweise.</summary>
    public void Hinweis(ITransientEvent h, Guid kennung, KettenKontext k, string ursache) =>
        hinweise?.Invoke(new HinweisZustellen(kennung, h, k.Stream, k.Version, k.Zeit, k.Korrelation, k.Akteur, ursache));

    private async Task ReicheWeiterAsync(string ort, EingangZustellen weiter, CancellationToken ct)
    {
        for (var versuch = 1; ; versuch++)
        {
            switch ((await wege.StelleZuAsync(weiter, frist, ct))?.Ausgang)
            {
                case Quittungsart.Fertig: return;
                case Quittungsart.Gescheitert:
                    throw new InvalidOperationException($"{ort}: der Kopf von {weiter.Instanz} ist an {weiter.Kennung} gescheitert.");
            }
            if (versuch >= Versuche)
                throw new InvalidOperationException($"{ort}: {weiter.Instanz} nimmt {weiter.Kennung} nach {versuch} Versuchen nicht an.");
            await Task.Delay(Pause(versuch), ct);
        }
    }

    internal static TimeSpan Pause(int versuch) => TimeSpan.FromMilliseconds(Math.Min(5_000, 100 * (1 << Math.Min(versuch, 6))));
}
