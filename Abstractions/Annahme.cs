namespace Abstractions;

/// <summary>
/// Marker einer ANNEHMENDEN Funktion ohne Eingang (docs/04 §4.7): sie rechnet nicht selbst — ihre Meldungen nimmt der Rechnerdienst ihrer Instanz an und
/// gibt sie hinein wie die Meldungen einer Funktion, die von selbst rechnet (dieselbe Übersetzung nach dem Typ, dieselben Ids aus der Kennung der
/// Meldung). Was sie meldet, steht im Typargument (Code-Fakt); ein <c>Auf</c> hat sie nicht. Heute nimmt der Rechnerdienst über HTTP an:
/// <c>POST /eingang/webhook/&lt;Pfad&gt;</c> auf dem Port der Instanz, als <see cref="Aufruf"/> (Kennung aus dem Kopf <c>kennung</c>, Inhalt = der Körper)
/// — darum meldet eine Annahme <see cref="Aufruf"/>, und ihre Werte nennen <see cref="Annahmevertrag.Pfad"/> und wahlweise <see cref="Annahmevertrag.Schluessel"/>.
/// <code>
/// public sealed class Webhook(Webhookkonfig konfig) : IFunktion, IAnnahme&lt;Aufruf&gt;;
/// </code>
/// </summary>
/// <typeparam name="TMeldung">Was die Annahme meldet.</typeparam>
public interface IAnnahme<TMeldung> where TMeldung : IMeldung { }

/// <summary>Die Werte einer Annahme, die der Rechnerdienst selbst liest (docs/04 §4.7): eine Stelle für Laufzeit, Werkbank und Prüfung.</summary>
public static class Annahmevertrag
{
    /// <summary>Der Pfad, unter dem der Rechnerdienst annimmt (<c>POST /eingang/webhook/&lt;Pfad&gt;</c>) — Pflicht, je Umgebung eindeutig.</summary>
    public const string Pfad = "Pfad";

    /// <summary>Das Geheimnis, das ein Absender im Kopf <see cref="SchluesselKopf"/> mitgibt — wahlweise; in der Umgebung als <c>${env:NAME}</c>.</summary>
    public const string Schluessel = "Schluessel";

    /// <summary>Der Kopf mit dem Schlüssel des Absenders.</summary>
    public const string SchluesselKopf = "schluessel";

    /// <summary>Der Kopf mit der Kennung des Aufrufs — Pflicht: nur so wirkt eine Wiederholung einmal.</summary>
    public const string KennungKopf = "kennung";

    /// <summary>Der Weg, unter dem der Rechnerdienst annimmt (ohne Pfad).</summary>
    public const string Route = "/eingang/webhook";

    /// <summary>Ein Pfad in seiner Form zum Vergleich (ohne führende und folgende Schrägstriche).</summary>
    public static string Normal(string? pfad) => (pfad ?? "").Trim().Trim('/');
}
