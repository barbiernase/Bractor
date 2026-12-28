namespace Abstractions;

/// <summary>
/// Marker eines GRAPHEN (docs/04 §4.4): <c>record X(Knoten…) : IGraph</c> — jeder Parameter ist ein Knoten (Name = Konfig-Schlüssel, Typ = eine
/// Funktion oder ein anderer Graph), die Reihenfolge bedeutet nichts. Jede innere Kante steht am nehmenden Knoten (<see cref="VonAttribute"/>), jeder
/// Kopf als <see cref="KopfAttribute"/> — je Eingangstyp genau einer; eine Funktion darf mehrfach im Graphen stehen. Was ein Knoten ausgibt und kein
/// Knoten über <c>Von</c> von ihm nimmt, verlässt den Graphen (an ein Aggregat, an den Kopf eines anderen Graphen, ein Hinweis). Ein Graph ist eine
/// Blaupause: er läuft als Instanz mit eigener Konfig (<c>umgebungen/&lt;name&gt;/graphen/&lt;instanz&gt;.json</c>), beliebig oft.
/// </summary>
public interface IGraph { }

/// <summary>
/// Die Kanten in einen Knoten (docs/04 §4.4): <c>[Von(nameof(A), nameof(B))] F Knoten</c> an einem Parameter eines Graphen nennt die Knoten desselben
/// Graphen, von denen er bekommt — je genannte Quelle die Eingänge, deren Typ sie ausgibt. Jedes Argument ist <c>nameof</c> eines anderen Parameters
/// (nie ein String-Literal). An einem Graphen im Graphen speist es seine Köpfe; <c>Von(nameof(Innerer))</c> meint die Ausgänge des inneren Graphen.
/// Eine Kante ist GESICHERT: der Absender wartet auf das „fertig“ des Empfängers, und erst wenn die ganze Kette fertig ist, ist der Kopf erledigt.
/// <c>[Von(nameof(A), Verlierbar = true)]</c> macht die Kanten dieses Attributs VERLIERBAR: einmal geschickt, ohne Antwort, sie halten den Kopf nicht
/// auf. Verschiedene Zustellungen an einem Knoten stehen in eigenen <c>[Von]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class VonAttribute(params string[] knoten) : Attribute
{
    /// <summary>Die Knoten, von denen dieser Knoten bekommt (Parameternamen desselben Graphen).</summary>
    public string[] Knoten { get; } = knoten;

    /// <summary>Darf eine Nachricht auf diesen Kanten verloren gehen (einmal geschickt, ohne „fertig“)? Ohne Angabe: gesichert.</summary>
    public bool Verlierbar { get; set; }
}

/// <summary>
/// Ein KOPF (docs/04 §4.4): <c>[Kopf] F Knoten</c> nimmt von außerhalb des Graphen (aus einem Decide, von einem Akteur, vom Ausgang eines anderen
/// Graphen) — die Ports, die keine genannte Quelle speist. An einem Graphen im Graphen macht es seine Köpfe zu Köpfen des äußeren.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class KopfAttribute : Attribute { }

/// <summary>
/// Eine Kette eines Graphen ist gescheitert (docs/04 §4.4): ein Knoten warf auch nach seinen Wiederholungen, sein „gescheitert“ reichte über die
/// gesicherten Kanten bis zum Kopf. Der Kopf ist geparkt; der Hinweis geht an die Akteure, die ihn hören.
/// </summary>
/// <param name="Instanz">Die Instanz des Graphen.</param>
/// <param name="Lauf">Die Kennung des Kopfs (des Eingangs, der die Kette startete).</param>
/// <param name="Knoten">Der Knoten, der scheiterte (Pfad im Graphen).</param>
/// <param name="Grund">Die Meldung des letzten Fehlers.</param>
public sealed record LaufGescheitert(string Instanz, Guid Lauf, string Knoten, string Grund) : ITransientEvent;

// ── Graph aus Funktionen mit SIGNATUR (docs/04 §4.4b): Zwischen den Knoten fließen Werte, keine Nachrichten. ──
//
// Eine Funktion ist dann eine gewöhnliche Methode, `Zusammenfassung Fuehre(Text text, int grenze)`. Woher ein Parameter seinen Wert bekommt, in dieser Reihenfolge:
//   1. ausdrücklich ([Nimmt])   2. eine Ausgabe desselben Typs   3. eine Ausgabe mit denselben Feldern, Feld für Feld   4. ein Feld gleichen Namens und passenden Typs
// — aus den Knoten in [Von] und aus dem Kopf, der jedem Knoten offensteht. Passt nichts oder mehreres, bricht der Build. Das Umfüllen schreibt der Generator als C#; geprüft ist es vor dem Lauf.
// Hinaus kommt ein Wert nur über eine Übersetzung an seinem Knoten ([Von<TGraph>] an ihrer Quelle): Sie macht aus ihm die Nachricht der Domäne. Eine Funktion gibt nie selbst einen Command oder ein Event.

/// <summary>Ein Graph mit seinem Kopf-Command. Jeder Knoten rechnet, sobald alle seine Werte da sind. Gesichert ist der Kopf: Nach einem Absturz rechnet der ganze Lauf neu, mit denselben Kennungen.</summary>
public interface IGraph<TKopf> : IGraph where TKopf : ICommand { }

/// <summary>Ausdrücklich, woher der Parameter <paramref name="parameter"/> der Funktion kommt.</summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class NimmtAttribute(string parameter) : Attribute
{
    public string Parameter { get; } = parameter;
    /// <summary>Der Knoten (<c>nameof</c>); er steht auch in <c>[Von]</c>.</summary>
    public string? Aus { get; set; }
    /// <summary>Statt der ganzen Ausgabe nur dieses Feld von ihr (<c>nameof</c>).</summary>
    public string? Feld { get; set; }
    /// <summary>Dieses Feld des Kopfs (<c>nameof</c>), oder <c>"*"</c>: der ganze.</summary>
    public string? Kopf { get; set; }
    /// <summary>Den Wert legt die Umgebung fest, am Knoten der Instanz.</summary>
    public bool Umgebung { get; set; }
}

/// <summary>Eine erklärte Ausgabe des Graphen. Mit ihr passt er als Knoten in einen anderen.</summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class AusgangAttribute<TWert> : Attribute { }

/// <summary>An der Quelle einer Übersetzung: der Wert, den DIESER Knoten DIESES Graphen ausgibt. Dahinter darf ihr Konstruktor den Kopf des Laufs und die <see cref="Herkunft"/> nehmen.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class VonAttribute<TGraph>(string knoten) : Attribute where TGraph : IGraph
{
    public string Knoten { get; } = knoten;
}
