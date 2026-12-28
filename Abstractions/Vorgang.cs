namespace Abstractions;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// DER VORGANG (Prozessmanager, docs/04 §4.4a). Er steht ÜBER den Aggregaten und definiert nur:
//
//     Start(Event)      geschieht das, beginnt ein neuer Vorgang
//     Auf(Event, …)     danach lauscht er nur; mehrere Events heißt: sobald alle da sind
//     Fertig, Abbruch   dann lauscht er nicht mehr
//
// Die Signatur sagt, was hinausgeht und was, falls es zurückgeht:
//
//     public Schritt<HaltePlatz, GibPlatzFrei> Start(ReiseAngefragt reise)
//         => (new HaltePlatz(reise.Platz), new GibPlatzFrei(reise.Platz));
//
// Kein State, kein Apply, kein if, keine Frist, kein Command an ihn: Muss etwas gezählt, gewählt oder befristet werden, entscheidet es ein Aggregat und sagt es mit einem Event.
// Er gehört zu keinem Aggregat; er hat eine eigene Kennung (aus dem Start-Event) und einen eigenen Verlauf im Log. Er lauscht nur den BETEILIGTEN: dem, bei dem das Start-Event geschah, und
// denen, die er selbst gerufen hat. Das Start-Event ist immer da: jedes Auf darf es dazunehmen. Eine Ablehnung ohne eigenes Auf heißt Abbruch. Geht er zurück, schickt er die
// Rück-Commands, der letzte Schritt zuerst; was sie bewirken, verhandelt das Aggregat. Lehnt es ab, kommt der Vorgang in Klärung.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>Ein Vorgang: genau ein <c>Start</c>, je Start-Event läuft einer. Der Generator schreibt ihm <c>Neu&lt;T&gt;()</c> (die Id eines Aggregats, das er selbst anlegt; je Vorgang immer
/// dieselbe), <c>IdAus&lt;T, TEvent&gt;()</c> (die des Aggregats, an dem das Event geschah) und seinen <see cref="Vorgangsplan"/>. Was die Umgebung festlegt, nimmt sein Konstruktor als <c>Werte</c>.</summary>
public interface IVorgang { }

/// <summary>Was hinausgeht (<paramref name="Hin"/>) und was, falls der Vorgang zurückgeht (<paramref name="Zurueck"/>). Ein Command ohne Schritt bleibt dann einfach stehen.</summary>
public sealed record Schritt<THin, TZurueck>(THin Hin, TZurueck Zurueck) : ISchritt where THin : IAggregatCommand where TZurueck : IAggregatCommand
{
    IAggregatCommand ISchritt.Hin => Hin;
    IAggregatCommand ISchritt.Zurueck => Zurueck;
    /// <summary>Geschrieben als Paar: <c>(hin, zurück)</c>.</summary>
    public static implicit operator Schritt<THin, TZurueck>((THin Hin, TZurueck Zurueck) paar) => new(paar.Hin, paar.Zurueck);
}
public interface ISchritt : IAusgabe { IAggregatCommand Hin { get; } IAggregatCommand Zurueck { get; } }

/// <summary>Der Vorgang ist abgeschlossen.</summary>
public sealed record Fertig : IAusgabe;
/// <summary>Es geht zurück.</summary>
public sealed record Abbruch : IAusgabe;
/// <summary>DIE GRENZE: ab hier geht der Vorgang nicht mehr zurück. Scheitert danach etwas, kommt er in Klärung.</summary>
public sealed record KeinZurueck : IAusgabe;

// ── Der Plan: was der Generator aus der Klasse schreibt, gewöhnliche Lambdas ohne Reflexion. Die Laufzeit (Infrastructure/Vorgaenge) kennt nur ihn, nie den Fachcode. ──

/// <param name="Start">Das Event, mit dem er beginnt.</param>
/// <param name="Werte">Baut den Record <c>Werte</c> aus Name und Typ je Wert; null, wenn der Vorgang keine nimmt.</param>
public sealed record Vorgangsplan(string Name, Type Start, IReadOnlyList<Zeilenplan> Zeilen, Func<Func<string, Type, object?>, object>? Werte = null);
/// <param name="Wenn">Worauf die Zeile hört; alle müssen da sein.</param>
/// <param name="Gibt">Baut den Vorgang (Lage, Werte) und ruft <c>Start</c> bzw. <c>Auf</c>.</param>
public sealed record Zeilenplan(bool IstStart, IReadOnlyList<Type> Wenn, Func<Vorgangslage, object?, IReadOnlyList<IAusgabe>> Gibt);
/// <param name="Kennung">Des Vorgangs, abgeleitet aus dem Start-Event.</param>
/// <param name="Da">Das jüngste Event dieses Typs.</param>
/// <param name="Ort">Das Aggregat, an dem es geschah.</param>
/// <param name="Herkunft">Des Events, das die Zeile auslöste.</param>
public sealed record Vorgangslage(Guid Kennung, Func<Type, IEvent> Da, Func<Type, Guid> Ort, Herkunft Herkunft)
{
    public Id<T> Neu<T>(string vorgang) where T : IState => new(Abstractions.Herkunft.Ableite($"vorgang:{vorgang}:{Kennung:N}:{typeof(T).FullName}"));
    /// <summary>Was eine Zeile gibt, in Reihenfolge; ein <c>IEnumerable</c> je Element.</summary>
    public static IReadOnlyList<IAusgabe> Gib(params object?[] teile) =>
        teile.SelectMany(t => t switch { null => [], IAusgabe a => [a], System.Collections.IEnumerable l => l.Cast<IAusgabe>(), _ => throw new InvalidOperationException($"Ein Vorgang gibt kein {t.GetType().Name} hinaus.") }).ToList();
}

// ── Sein Verlauf im Log: der Stream des Vorgangs. Daraus ist nach einem Absturz alles wieder da; was er schon weiß, liest er nie nach. Einträge des Rahmens, kein Aggregat sieht sie. ──

public sealed record VorgangBegonnen(string Vorgang, Guid Strom, int Version) : IEvent, IRahmenEvent;
/// <summary>Er hat dieses Event eines Beteiligten gehört. Was daraus folgt, steht im selben Append dahinter.</summary>
public sealed record VorgangGehoert(Guid Strom, int Version, string Event) : IEvent, IRahmenEvent;
/// <summary>Das geht hinaus. Geschickt wird es danach, so oft, bis es entschieden ist; die Command-Id folgt aus Vorgang und Nummer.</summary>
public sealed record VorgangSchritt(int Nr, IAggregatCommand Hin, IAggregatCommand? Zurueck) : IEvent, IRahmenEvent;
/// <param name="Ruecknahme">Der Ausgang des Rück-Commands, nicht des Schritts selbst.</param>
/// <param name="Ablehnung">Der Hinweis, mit dem das Aggregat ablehnte (Typ und Inhalt): er steht sonst nirgends. Null bei einer Ablehnung, deren Antwort verloren ging.</param>
public sealed record VorgangEntschieden(int Nr, bool Ruecknahme, bool Abgelehnt, string? Ablehnung = null, string? Inhalt = null) : IEvent, IRahmenEvent;
public sealed record VorgangGrenze : IEvent, IRahmenEvent;
public sealed record VorgangRueckweg(string Grund) : IEvent, IRahmenEvent;
public sealed record VorgangBeendet(Vorgangsende Ende, string? Grund = null) : IEvent, IRahmenEvent;
public enum Vorgangsende { Abgeschlossen, Zurueckgenommen, InKlaerung }
