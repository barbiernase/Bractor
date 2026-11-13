using System.Runtime.CompilerServices;
using Abstractions;

namespace Infrastructure.Funktionen;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// FUNKTION ALS BAUSTEIN (docs/04 §4.4, docs/10 §10.3): je Funktion (Klasse = im Host, Schnittstelle = draußen oder mit Umsetzung im Host) ein
// generierter Eintrag — Eingänge, Ausgaben, Lese-Fähigkeiten, wie sie gebaut wird und ihre reflexionsfreie Rechnung. Die Kette tragen Wurzel, Parent
// und Kinder (FunktionsLaufzeitWiring), nicht die Funktion.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Ein <c>Auf</c> einer Funktion (Index in <see cref="FunktionsBaustein.Eingaenge"/> = seine Nummer): sein (erster) Eingangstyp, ob die Ausgabe ein
/// Strom ist, was herauskommen kann, seine Lese-Fähigkeiten und alle Typen seiner Ports.
/// </summary>
/// <param name="Strom">Die Ausgabe ist ein Strom (viele Ausgaben je Eingang, jede gesendet, bevor die nächste kommt).</param>
/// <param name="Ausgaben">Die konkreten Ausgabe-Typen (die Fälle der Signatur).</param>
/// <param name="Faehigkeiten">Die Lese-Fähigkeiten des <c>Auf</c> (eine solche Funktion läuft nur im Host).</param>
/// <param name="Typen">Alle Typen, die das <c>Auf</c> an seinen Ports nimmt (ein Join hat mehrere; leer = nur <paramref name="Typ"/>).</param>
public sealed record FunktionsEingang(Type Typ, bool Strom, IReadOnlyList<Type> Ausgaben, IReadOnlyList<Type> Faehigkeiten,
    IReadOnlyList<Type>? Typen = null)
{
    /// <summary>Alle Typen der Ports.</summary>
    public IReadOnlyList<Type> Ports => Typen is { Count: > 0 } t ? t : [Typ];
}

/// <summary>
/// Eine Funktion in Baustein-Form: generiert (<c>GeneratedFunktionsBausteine</c>) für jede Funktions-Klasse — oder zur Laufzeit für die ARBEIT eines
/// Akteurs (<see cref="Arbeit"/>): die Commands, die er hört, rechnet draußen eine Sitzung, die ihn verkörpert.
/// </summary>
/// <param name="Baue">Die generierte Fabrik der Klasse — im Bereich der Aktivierung, mit ihrem Zustand (<see cref="Zustand{T}"/>, null ohne
/// <c>IZustand&lt;T&gt;</c>); null = draußen (die Arbeit eines Akteurs).</param>
/// <param name="Dienste">Was der Konstruktor der Klasse braucht (Dienste, Konfig-Records) — für die Boot-Prüfung der Bindung.</param>
/// <param name="Rechne">Die Rechnung: Eingang → Strom der Ausgaben (Commands, Hinweise), wie die Signatur sie zulässt (null = draußen).</param>
/// <param name="Zustand">Der Zustand (<c>IZustand&lt;T&gt;</c> im Konstruktor, docs/04 §4.4), gesichert je Instanz und Knoten — null = ohne Zustand.</param>
/// <param name="Selbst">Eine Funktion ohne Eingang (docs/04 §4.7): die Nummer, unter der die Rechnung ihr <c>Auf</c> ohne Nachricht ruft (null = eine
/// Funktion mit Eingang).</param>
/// <param name="Meldet">Was eine Funktion ohne Eingang meldet (ihre Meldungen, <c>IMeldung</c>).</param>
/// <param name="Annahme">Eine ANNEHMENDE Funktion ohne Eingang (<c>IAnnahme&lt;TMeldung&gt;</c>): sie rechnet nicht, ihre Meldungen nimmt der Rechnerdienst an.</param>
public sealed record FunktionsBaustein(
    Type Typ,
    string Name,
    IReadOnlyList<FunktionsEingang> Eingaenge,
    Func<IServiceProvider, object?, object>? Baue,
    IReadOnlyList<Type> Dienste,
    FunktionsRechnung? Rechne,
    FunktionsZustandsform? Zustand = null,
    int? Selbst = null,
    IReadOnlyList<Type>? Meldet = null,
    bool Annahme = false)
{
    /// <summary>Eine Funktion ohne Eingang — sie rechnet von selbst oder nimmt an; sie läuft als Instanz auf einem Rechner, nie in einem Graphen.</summary>
    public bool OhneEingang => Selbst is not null || Annahme;

    /// <summary>Der Wirker im Log (Spur): <c>funktion:&lt;Name&gt;</c>.</summary>
    public string Wirker => WirkerId.FuerFunktion(Name);

    /// <summary>Der Eingang für einen Typ, oder null.</summary>
    public FunktionsEingang? Eingang(Type typ) => Eingaenge.FirstOrDefault(e => e.Ports.Contains(typ));

    /// <summary>Die Antwort-Events (ein Ziel entschied sie auf einen Command der Funktion hin) mit der Nummer ihres <c>Auf</c>.</summary>
    public IReadOnlyDictionary<Type, int> Antworten() =>
        Eingaenge.Select((e, i) => (e, i)).Where(x => typeof(IEvent).IsAssignableFrom(x.e.Typ))
            .ToDictionary(x => x.e.Typ, x => x.i);

    /// <summary>Hat irgendein Eingang Lese-Fähigkeiten? Dann läuft die Funktion nur im Host.</summary>
    public bool Liest => Eingaenge.Any(e => e.Faehigkeiten.Count > 0);
}

/// <summary>
/// Bringt jede erlaubte Rückgabe eines <c>Auf</c> (konkreter Typ, <c>OneOf</c>, je auch als Task; ein Strom) auf einen Strom von Ausgaben — der
/// Generator ruft die passende Form, mit einer Abbildung je Element (<c>x =&gt; x.Value</c> für OneOf). Ein leerer Strom heißt „nichts“.
/// </summary>
public static class Ausgaben
{
    public static async IAsyncEnumerable<TA> Einzeln<T, TA>(T wert, Func<T, TA?> abbildung) where TA : class
    {
        await Task.CompletedTask;
        if (abbildung(wert) is { } a) yield return a;
    }

    public static async IAsyncEnumerable<TA> EinzelnAsync<T, TA>(Task<T> wert, Func<T, TA?> abbildung) where TA : class
    {
        if (abbildung(await wert.ConfigureAwait(false)) is { } a) yield return a;
    }

    public static async IAsyncEnumerable<TA> Strom<T, TA>(IEnumerable<T>? strom, Func<T, TA?> abbildung,
        [EnumeratorCancellation] CancellationToken ct = default) where TA : class
    {
        await Task.CompletedTask;
        if (strom is null) yield break;
        foreach (var x in strom)
        {
            ct.ThrowIfCancellationRequested();
            if (abbildung(x) is { } a) yield return a;
        }
    }

    public static async IAsyncEnumerable<TA> StromAsync<T, TA>(IAsyncEnumerable<T>? strom, Func<T, TA?> abbildung,
        [EnumeratorCancellation] CancellationToken ct = default) where TA : class
    {
        if (strom is null) yield break;
        await foreach (var x in strom.WithCancellation(ct).ConfigureAwait(false))
            if (abbildung(x) is { } a) yield return a;
    }
}
