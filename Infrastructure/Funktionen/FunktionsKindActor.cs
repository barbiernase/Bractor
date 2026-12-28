using Abstractions;
using Infrastructure.Lebenszyklus;
using Microsoft.Extensions.Logging;
using Proto;

namespace Infrastructure.Funktionen;

/// <summary>Der Parent gibt einem Kind einen Aufruf zu rechnen.</summary>
public sealed record KindRechne(KnotenAufruf Aufruf);

/// <summary>
/// Das Kind meldet den Aufruf fertig — mit seinen Ausgaben an Knoten des Graphen und dem Schnappschuss seiner Zustände — oder gescheitert
/// (<paramref name="Fehler"/>) und ist wieder frei.
/// </summary>
/// <param name="Knoten">In einem Lauf: der Knoten, an dem er scheiterte.</param>
public sealed record KindFertig(Guid Kennung, string? Fehler, PID Kind, IReadOnlyList<KnotenAusgabe> Ausgaben, byte[]? Zustand = null, string? Knoten = null);

/// <summary>
/// Ein KIND eines Knotens (docs/04 §4.4): eine Umsetzung seiner Funktion mit ihrer Aktivierung (Bereich, Technik, Zustand), ein Aufruf zugleich. Es rechnet das <c>Auf</c> und bringt jede Ausgabe hinaus — einen Command an ein
/// Aggregat sofort über den Emitter mit der Id aus Aufruf, Ort und Stelle (die Inbox verwirft eine Wiederholung; die Antwort rechnet die Funktion gleich
/// weiter), einen Command ohne Ziel an einen Knoten desselben Graphen erst mit dem Erfolg (im Ergebnis an den Parent, der ihn nach der Wegtabelle
/// weitergibt), einen anderen an den Kopf der Instanz, die ihn nimmt (gewartet wird, bis ihre Kette fertig ist), einen Hinweis verlierbar. Geht eine
/// Ausgabe in eine ÜBERSETZUNG, rechnet das Kind sie inline und bringt ihr Ergebnis ebenso hinaus — mit Ort und Wirker der Übersetzung (docs/04 §4.4).
/// Das <see cref="KnotenKonfig.Zeitlimit"/> begrenzt eine Rechnung; danach gilt sie als gescheitert.
/// </summary>
public sealed class FunktionsKindActor(
    FunktionsTraeger traeger,
    IServiceProvider dienste,
    IFunktionsWege wege,
    Verkettung koepfe,
    Func<IAggregatCommand, Guid, Guid, CancellationToken, Task<Infrastructure.Emit.EmitAntwort>> sende,
    IFaehigkeitsFabrik? faehigkeiten = null,
    ILogger? logger = null,
    TimeSpan? frist = null,
    Action<HinweisZustellen>? hinweise = null) : RahmenActor(logger)
{
    /// <summary>So lange wartet ein Kind auf die Antwort eines fremden Kopfs, bevor es den Eingang erneut zustellt (derselbe, dieselbe Kennung).</summary>
    public static readonly TimeSpan StandardFrist = TimeSpan.FromSeconds(60);

    /// <inheritdoc cref="Kettenausgang.Versuche"/>
    public const int Versuche = Kettenausgang.Versuche;

    private readonly Kettenausgang _ausgang = new(wege, koepfe, sende, hinweise, frist ?? StandardFrist);
    private FunktionsAktivierung? _aktivierung;

    protected override async Task BeginneAsync(IContext context)
    {
        if (traeger.Aktivierung is null) return;   // draußen: ein Arbeiter rechnet
        _aktivierung = traeger.Aktivierung(dienste);
        await _aktivierung.BeginneAsync();
    }

    protected override async ValueTask FreigebenAsync()
    {
        if (_aktivierung is not null) await _aktivierung.DisposeAsync();
    }

    protected override Task BehandleAsync(IContext context)
    {
        switch (context.Message)
        {
            case KindRechne r:
                var parent = context.Parent;
                var selbst = context.Self;
                var abbruch = CancellationTokenSource.CreateLinkedTokenSource(Stopp);
                if (traeger.Zeitlimit > TimeSpan.Zero) abbruch.CancelAfter(traeger.Zeitlimit);
                var ausgaben = new List<KnotenAusgabe>();
                Neben(context, _ => RechneAsync(r.Aufruf, ausgaben, abbruch.Token), t =>
                {
                    abbruch.Dispose();
                    var fehler = t.IsFaulted ? t.Exception!.GetBaseException().Message : t.IsCanceled ? "abgebrochen (Zeitlimit oder Stopp)" : null;
                    if (t.IsFaulted)
                        logger?.LogWarning(t.Exception?.GetBaseException(), "[Funktionen] {Ort}: Aufruf {Kennung} gescheitert", traeger.Ort, r.Aufruf.Kennung);
                    if (parent is not null)
                        context.Send(parent, fehler is null
                            ? new KindFertig(r.Aufruf.Kennung, null, selbst, ausgaben, _aktivierung?.Schnappschuss())
                            : new KindFertig(r.Aufruf.Kennung, fehler, selbst, Array.Empty<KnotenAusgabe>()));
                    return Task.CompletedTask;
                });
                break;
        }
        return Task.CompletedTask;
    }

    private async Task RechneAsync(KnotenAufruf a, List<KnotenAusgabe> ausgaben, CancellationToken ct)
    {
        using var akteur = Akteure.AkteurHerkunft.Aus(a.Kontext.Akteur);
        using var bereich = traeger.Liest
            ? (faehigkeiten ?? throw new InvalidOperationException($"{traeger.Name} liest Fähigkeiten, aber es gibt keine Fähigkeits-Fabrik.")).Oeffne()
            : null;
        var warten = new List<Task>();
        await RechneAsync(a, a.Operation, [a.Nachricht], a.Kontext.Herkunft(traeger.Name), a.Kennung, a.Kontext.Ursache ?? Spur.Ursache(a.Kontext.Stream, a.Kontext.Version),
            bereich, ausgaben, warten, ct);
        await Task.WhenAll(warten);
    }

    /// <summary>
    /// Rechnet ein <c>Auf</c> — die Operation des Aufrufs oder die Antwort auf einen ihrer Commands (ein Event, das ein Ziel darauf hin entschied; Kennung
    /// aus Aufruf, Stelle und Nummer). Ausgaben an Knoten des Graphen sammelt es in <paramref name="ausgaben"/>, Wege zu fremden Köpfen in <paramref name="warten"/>.
    /// </summary>
    private async Task RechneAsync(KnotenAufruf a, int auf, object?[] argumente, Herkunft herkunft, Guid kennung, string ursache, IFaehigkeiten? bereich,
        List<KnotenAusgabe> ausgaben, List<Task> warten, CancellationToken ct)
    {
        // Die Spur nennt den Schritt der Kette (Instanz und Knoten) — seine Karte; Herkunft und Ids leiten weiter aus der Funktion ab.
        using var spur = Spur.Von(ursache, traeger.Instanz is { Length: > 0 } inst ? WirkerId.FuerKnoten(inst, traeger.Knoten) : WirkerId.FuerFunktion(traeger.Name));
        var stelle = 0;
        var strom = traeger.Rechne!(_aktivierung!.Umsetzung, auf, argumente, herkunft, bereich, ct);
        await foreach (var x in strom.WithCancellation(ct))
        {
            var i = stelle++;
            if (traeger.Uebersetzungen.Fuer(x.GetType()) is { Length: > 0 } uebersetzungen)
            {
                foreach (var u in uebersetzungen) await UebersetzeAsync(a, u, x, i, kennung, ursache, ausgaben, warten, ct);
                if (!traeger.ImGraphen.Contains(x.GetType())) continue;   // sonst nimmt ihn auch eine Funktion des Graphen
            }
            switch (x)
            {
                case IAggregatCommand c:
                    // Commands an Aggregate der Reihe nach (ein Ziel sieht sie in der Reihenfolge der Funktion); die Antwort rechnet die Funktion gleich weiter.
                    var antwort = await _ausgang.SendeAsync(traeger.Ort, c, Kettenvertrag.Befehl(kennung, traeger.Ort, i, c), a.Kontext, ct);
                    for (var j = 0; j < antwort.Events.Count; j++)
                    {
                        var (ev, version) = (antwort.Events[j].Event, antwort.Events[j].Version);
                        if (traeger.Antworten?.TryGetValue(ev.GetType(), out var antwortAuf) != true) continue;
                        await RechneAsync(a, antwortAuf, [ev], new Herkunft(c.Ziel, version, a.Kontext.Zeit, herkunft.Akteur, WirkerId.FuerFunktion(traeger.Name)),
                            Kettenvertrag.Antwort(kennung, traeger.Ort, i, j), Spur.Ursache(c.Ziel, version), bereich, ausgaben, warten, ct);
                    }
                    break;
                case ITransientEvent h:
                    _ausgang.Hinweis(h, Kettenvertrag.Ausgabe(kennung, traeger.Ort, i), a.Kontext, ursache);
                    break;
                case ICommand weiter when traeger.ImGraphen.Contains(weiter.GetType()):
                    // An einen Knoten desselben Graphen: erst mit dem Erfolg sichtbar (der Parent gibt ihn nach der Wegtabelle weiter).
                    ausgaben.Add(new KnotenAusgabe(ausgaben.Count, weiter));   // Stelle über den ganzen Aufruf (auch aus Antworten): Unterläufe, Ids
                    break;
                case ICommand weiter:
                    _ausgang.ZuFremdemKopf(traeger.Ort, weiter, Kettenvertrag.Ausgabe(kennung, traeger.Ort, i), a.Kontext, warten, ct);
                    break;
                default:
                    throw new InvalidOperationException($"{traeger.Name} gab {x.GetType().Name} aus — eine Funktion gibt Commands und Hinweise aus, "
                        + "nie ein Event (docs/04 §4.4).");
            }
        }
    }

    /// <summary>
    /// Eine Übersetzung der Domäne inline (docs/04 §4.4): aus der Ausgabe <paramref name="x"/> genau eine Nachricht, Feld für Feld. Ein
    /// Command an ein Aggregat geht sofort über den Emitter (Id aus Aufruf, Ort der Übersetzung und Stelle). Ein Command ohne Ziel
    /// geht an den Kopf der Instanz, die ihn nimmt. Die Spur nennt die Übersetzung als Wirker.
    /// </summary>
    private async Task UebersetzeAsync(KnotenAufruf a, UebersetzungPlan u, object x, int i, Guid kennung, string ursache, List<KnotenAusgabe> ausgaben,
        List<Task> warten, CancellationToken ct)
    {
        var ort = traeger.Instanz + "/" + u.Name;
        using var spur = Spur.Von(ursache, WirkerId.FuerUebersetzung(u.Name));
        switch (u.Rechne(x, null))
        {
            case IAggregatCommand c:
                await _ausgang.SendeAsync(ort, c, Kettenvertrag.Befehl(kennung, ort, i, c), a.Kontext, ct);   // was sein Aggregat daraufhin entscheidet, liest der Übersetzer aus dem Log
                break;
            case ICommand weiter:
                _ausgang.ZuFremdemKopf(ort, weiter, Kettenvertrag.Ausgabe(kennung, ort, i), a.Kontext, warten, ct);
                break;
            case var y:
                throw new InvalidOperationException($"{ort}: die Übersetzung gab {y.GetType().Name} aus — sie erzeugt einen Command.");
        }
    }
}
