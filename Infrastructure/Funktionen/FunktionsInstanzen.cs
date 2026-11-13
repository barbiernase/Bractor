using Abstractions;
using Infrastructure.Akteure;
using Infrastructure.Umgebung;

namespace Infrastructure.Funktionen;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// INSTANZEN DER FUNKTIONEN OHNE EINGANG (docs/04 §4.7): eine Funktion, die von selbst rechnet (ein Auf ohne Nachricht) oder annimmt (IAnnahme<Aufruf>),
// läuft als Instanz auf einem Rechner (umgebungen/<name>/funktionen/<instanz>.json: Funktion, Rechner, Token, Werte). Sie läuft im RECHNERDIENST ihres
// Rechners (Host.Rechner, Client.Infrastructure/Instanzen): ein Läufer, der rechnet und über die Leitung hineingibt wie eine App, bzw. eine Annahme auf
// dem Port der Instanz. Was sie meldet, macht eine Übersetzung nach dem Typ zum Command. Hier steht nur der Plan, geprüft — derselbe für den
// Rechnerdienst und für den Start des Hosts, der die Instanzen der Umgebung prüft.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Eine Instanz einer Funktion ohne Eingang, geprüft (<see cref="FunktionsInstanzen.Aus"/>): ihr Name, die Funktion (ihr Baustein), der Akteur, für den sie
/// hineingibt, die Übersetzungen je Meldung, die Werte (als Knoten-Konfig für die Aktivierung), der Rechner und das Token; bei einer Annahme ihr Pfad,
/// wahlweise ihr Schlüssel (<see cref="Annahmevertrag"/>) und der Port, auf dem der Rechnerdienst annimmt.
/// </summary>
public sealed record FunktionsInstanz(string Name, FunktionsBaustein Art, string Akteur, IReadOnlyDictionary<Type, UebersetzungPlan[]> Uebersetzungen,
    KnotenKonfig Konfig, string Rechner, string Token = "", string? Pfad = null, string? Schluessel = null, int Port = 0)
{
    /// <summary>Eine Annahme (<c>IAnnahme&lt;TMeldung&gt;</c>): der Rechnerdienst nimmt ihre Meldungen auf dem Port der Instanz an — kein Läufer.</summary>
    public bool Annahme => Art.Annahme;

    /// <summary>Der Name im Log, in der Spur und als Schlüssel ihrer Ids: der Name der Instanz.</summary>
    public string Ort => Name;

    /// <summary>Der Bereich der Aktivierung (Konfig, Technik-Wahl): <c>eingang:Instanz</c> mit der Funktion als Knoten.</summary>
    public KnotenKontext Kontext => new("eingang:" + Name, Art.Name, Konfig);
}

/// <summary>Die Instanzen der Funktionen ohne Eingang einer Umgebung — beim Start geprüft.</summary>
public sealed class FunktionsInstanzen(IReadOnlyList<FunktionsInstanz> alle)
{
    public static readonly FunktionsInstanzen Keine = new(Array.Empty<FunktionsInstanz>());

    public IReadOnlyList<FunktionsInstanz> Alle { get; } = alle;

    /// <summary>
    /// Prüft die Instanzen der Funktionen ohne Eingang (Boot-Fehler mit der Instanz als Karte) und plant sie: die Funktion gibt es und sie ist eine ohne
    /// Eingang; die Werte nennen nur Felder ihrer Konfig-Records (das prüft die Bindung); jede ihrer Meldungen nimmt mindestens eine Übersetzung (mehrere
    /// sind eine Gabel); das Token gibt es, und ein Akteur des Tokens darf, was die Übersetzungen machen — der erste in der Reihenfolge des Tokens ist der
    /// Akteur der Instanz. Eine Annahme braucht einen Pfad (je Umgebung eindeutig) und einen Port.
    /// </summary>
    /// <param name="instanzen">Die Instanzen, die geplant werden (der Start des Hosts: alle; ein Rechnerdienst: die seines Rechners).</param>
    /// <param name="tokens">Token → seine Akteure (Abschnitt <c>Identitaeten:Tokens</c>); null = ohne Tor (dann alle Akteure, die dürfen).</param>
    public static FunktionsInstanzen Aus(IReadOnlyDictionary<string, FunktionsInstanzKonfig> instanzen, IReadOnlyList<FunktionsBaustein> bausteine,
        Uebersetzungen uebersetzungen, IReadOnlyDictionary<string, AkteurRechte> akteure, IReadOnlyDictionary<string, IReadOnlyList<string>>? tokens)
    {
        var alle = new List<FunktionsInstanz>();
        var pfade = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, k) in instanzen.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var karte = Rechnerregeln.FunktionsKarte(name);
            var wo = $"Funktions-Instanz {name}";
            var art = bausteine.FirstOrDefault(b => b.Name == k.Funktion && b.OhneEingang)
                ?? throw new BootFehler($"{wo}: {(k.Funktion.Length == 0 ? "keine Funktion genannt" : k.Funktion + " ist keine Funktion ohne Eingang")} "
                    + "(eine Klasse : IFunktion mit IAsyncEnumerable<T> Auf(CancellationToken), oder eine Annahme; bekannt: "
                    + string.Join(", ", bausteine.Where(b => b.OhneEingang).Select(b => b.Name).DefaultIfEmpty("keine")) + ").", karte);
            // Je Meldung die Übersetzungen nach ihrem Typ (Invariante 3) — ohne eine gäbe die Instanz die Meldung nie hinein.
            var je = new Dictionary<Type, UebersetzungPlan[]>();
            foreach (var meldung in art.Meldet ?? [])
            {
                var passend = uebersetzungen.Fuer(meldung).ToArray();
                if (passend.Length == 0)
                    throw new BootFehler($"{wo}: keine Übersetzung nimmt {meldung.Name} — class {meldung.Name}_{{Command}}_1({meldung.Name} source) : "
                        + $"ITranslate<{meldung.Name}, {{Command}}> macht daraus einen Command.", karte);
                je[meldung] = passend;
            }
            // Wer hineingibt: ein Akteur des Tokens, der alles darf, was die Übersetzungen machen.
            IReadOnlyList<string> kandidaten = akteure.Keys.Order(StringComparer.Ordinal).ToList();
            if (tokens != null)
            {
                if (k.Token.Length == 0) throw new BootFehler($"{wo}: kein Token — eine Instanz gibt im Namen eines Akteurs hinein (Identitaeten:Tokens).", karte);
                if (!tokens.TryGetValue(k.Token, out var ta)) throw new BootFehler($"{wo}: das Token „{k.Token}“ gibt es nicht (Identitaeten:Tokens).", karte);
                kandidaten = ta;
            }
            var ziele = je.Values.SelectMany(x => x).Select(u => u.Aus).Distinct().ToList();
            var akteur = kandidaten.FirstOrDefault(a => akteure.TryGetValue(a, out var r) && ziele.All(r.DarfHinein))
                ?? throw new BootFehler($"{wo}: kein Akteur{(k.Token.Length > 0 ? " des Tokens " + k.Token : "")} darf, was sie hineingibt ("
                    + string.Join(", ", ziele.Select(z => z.Name)) + ") — IDarf<…> am Akteur.", karte);
            var konfig = k.AlsKnoten();
            if (art.Annahme)
            {
                var pfad = Annahmevertrag.Normal(k.Werte.GetValueOrDefault(Annahmevertrag.Pfad));
                if (pfad.Length == 0)
                    throw new BootFehler($"{wo}: {k.Funktion} nimmt unter einem Pfad an — der Wert „{Annahmevertrag.Pfad}“ fehlt "
                        + $"(POST {Annahmevertrag.Route}/<{Annahmevertrag.Pfad}>).", karte);
                if (pfad.Any(c => char.IsWhiteSpace(c) || c is '?' or '#' or '\\'))
                    throw new BootFehler($"{wo}: Pfad „{pfad}“ ist kein Pfad (ohne Leerzeichen, ?, # und \\).", karte);
                if (k.Port <= 0)
                    throw new BootFehler($"{wo}: {k.Funktion} nimmt an — die Instanz braucht einen Port, auf dem ihr Rechnerdienst annimmt.", karte);
                if (pfade.TryGetValue(pfad, out var schon))
                    throw new BootFehler($"{wo}: Pfad „{pfad}“ nimmt schon {schon} an — ein Pfad gehört je Umgebung genau einer Instanz.", karte);
                pfade[pfad] = name;
                var schluessel = k.Werte.GetValueOrDefault(Annahmevertrag.Schluessel) is { Length: > 0 } s ? s : null;
                alle.Add(new FunktionsInstanz(name, art, akteur, je, konfig, k.Rechner, k.Token, pfad, schluessel, k.Port));
                continue;
            }
            alle.Add(new FunktionsInstanz(name, art, akteur, je, konfig, k.Rechner, k.Token));
        }
        return new FunktionsInstanzen(alle);
    }

    /// <summary>Die Instanzen, die von selbst rechnen (je eine ein Läufer im Rechnerdienst ihres Rechners).</summary>
    public IEnumerable<FunktionsInstanz> Rechnende => Alle.Where(e => !e.Annahme);

    /// <summary>Die Instanzen, die annehmen (der Rechnerdienst ihres Rechners, auf dem Port der Instanz).</summary>
    public IEnumerable<FunktionsInstanz> Annehmende => Alle.Where(e => e.Annahme);

    /// <summary>Die Aktivierungen der Instanzen für die Technik-Bindung: ihr Kontext (Werte, Technik-Wahl) und die Klasse ihrer Funktion.</summary>
    public IEnumerable<(KnotenKontext Knoten, Type Umsetzung)> Bindungen() => Alle.Select(e => (e.Kontext, e.Art.Typ));
}
