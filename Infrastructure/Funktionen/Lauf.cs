using Abstractions;
using Microsoft.Extensions.Configuration;

namespace Infrastructure.Funktionen;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// DER LAUF (docs/04 §4.4b): ein Graph aus Funktionen mit Signatur (IGraph<TKopf>). Zwischen den Knoten fließen Werte. Für die Kette ist er EIN Schritt (GraphPlan.LaufSchritt): Der Kopf ist
// gesichert, und was scheitert, rechnet neu — mit denselben Kennungen, also wirkt jeder Command einmal. Dateien schreiben oder Briefe schicken kann eine Funktion dabei zweimal.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>Woher ein Parameter seinen Wert bekommt (generiert; geprüft beim Bauen, CQRS133).</summary>
/// <param name="Knoten">Der Knoten, aus dessen Ausgabe vom Typ <paramref name="Von"/> er kommt; null: aus dem Kopf bzw. der Umgebung.</param>
/// <param name="Lies">Bildet den Wert aus der Ausgabe bzw. dem Kopf: sie selbst, ein Feld, oder Feld für Feld umgefüllt.</param>
/// <param name="Umgebung">Liest den Wert, den die Umgebung am Knoten der Instanz festlegt.</param>
public sealed record LaufZufluss(string Parameter, string? Knoten = null, Type? Von = null, Func<object, object?>? Lies = null, Func<IConfigurationSection, object?>? Umgebung = null);

/// <summary>Ein Knoten: eine Funktion (<paramref name="Rechne"/>) oder ein ganzer Graph (<paramref name="Teil"/>).</summary>
/// <param name="Rechne">Ruft <c>Fuehre</c> mit den Werten in der Reihenfolge von <paramref name="Nimmt"/>; je Ausgabe ein Element.</param>
/// <param name="TeilKopf">Bildet aus den Werten den Kopf des Teilgraphen.</param>
public sealed record LaufKnoten(string Name, string Funktion, IReadOnlyList<LaufZufluss> Nimmt, Type? Umsetzung = null, Func<IServiceProvider, object>? Baue = null,
    Func<object, object?[], Herkunft, CancellationToken, IAsyncEnumerable<object>>? Rechne = null, LaufPlan? Teil = null, Func<object?[], object>? TeilKopf = null);

/// <param name="Ausgaenge">Die erklärten Ausgaben: mit ihnen steht er als Knoten in einem anderen Graphen.</param>
public sealed record LaufPlan(string Graph, Type Kopf, IReadOnlyList<LaufKnoten> Knoten, IReadOnlyList<(string Knoten, Type Typ)> Ausgaenge)
{
    /// <summary>Die Funktionen mit ihrem Pfad (<c>Gewinnen.Lesen</c>), auch die der Teilgraphen: unter ihm stehen ihre Werte in der Instanz.</summary>
    public IEnumerable<(string Pfad, LaufKnoten Knoten)> Funktionen(string pfad = "") => Knoten.SelectMany(k => k.Teil is { } t ? t.Funktionen(pfad + k.Name + ".") : [(pfad + k.Name, k)]);
}

/// <summary>Ein Wert auf dem Weg durch den Lauf, mit den Nummern der Nachrichten, aus denen er stammt (nur im Testlauf).</summary>
public readonly record struct Laufwert(object Wert, long[] Nr);

/// <summary>Was ein Knoten ausgab. Die Kennung ist bei jeder Wiederholung dieselbe: aus Kopf, Pfad und der Zahl seiner Ausgaben davor.</summary>
public sealed record Laufausgabe(string Graph, string Knoten, string Pfad, Laufwert Wert, Guid Kennung, Laufwert Kopf);

/// <summary>Ein Knoten kam nicht durch.</summary>
public sealed class LaufFehler(string knoten, Exception grund) : Exception(grund.Message, grund) { public string Knoten => knoten; }

/// <summary>
/// Rechnet einen Lauf nur aus seinem Plan, Knoten für Knoten. Ein Knoten rechnet, sobald alles da ist; nimmt er aus einem Strom, je Element einmal. Kommt nichts mehr, ist der Lauf zu Ende — ein
/// Zweig, der nicht genommen wurde, endet still.
/// </summary>
/// <param name="rechne">Eine Funktion: Pfad, Knoten, Werte, Kennung dieser Rechnung, woraus die Werte stammen → ihre Ausgaben.</param>
/// <param name="gib">Jede Ausgabe jedes Knotens, sobald sie da ist: von hier geht sie hinaus, wenn eine Übersetzung sie nimmt.</param>
/// <param name="umgebung">Der Wert, den die Umgebung an diesem Pfad für diesen Parameter festlegt.</param>
public sealed class Graphlauf(Func<string, LaufKnoten, object?[], Guid, long[], Task<IReadOnlyList<Laufwert>>> rechne, Func<Laufausgabe, Task> gib, Func<string, LaufZufluss, object?> umgebung)
{
    public async Task<IReadOnlyList<(Type Typ, Laufwert Wert)>> LaufeAsync(LaufPlan plan, Laufwert kopf, Guid lauf, CancellationToken ct, string pfad = "")
    {
        var (hinaus, zahl) = (new List<(Type, Laufwert)>(), new Dictionary<string, int>(StringComparer.Ordinal));
        var da = plan.Knoten.ToDictionary(k => k.Name, _ => new Dictionary<string, Laufwert>(StringComparer.Ordinal), StringComparer.Ordinal);
        var bereit = new Queue<(LaufKnoten Knoten, object?[] Werte, long[] Nr)>();
        foreach (var k in plan.Knoten.Where(k => k.Nimmt.All(z => z.Knoten is null))) Pruefe(k);
        while (bereit.TryDequeue(out var n))
        {
            ct.ThrowIfCancellationRequested();
            var k = n.Knoten;
            if (k.Teil is { } teil)
                foreach (var (_, w) in await LaufeAsync(teil, new Laufwert(k.TeilKopf!(n.Werte), n.Nr), Kennung(k.Name), ct, pfad + k.Name + ".")) await GibAsync(k, w);
            else
                foreach (var w in await rechne(pfad + k.Name, k, n.Werte, Kennung(k.Name), n.Nr)) await GibAsync(k, w);
        }
        return hinaus;

        void Pruefe(LaufKnoten k)
        {
            var w = da[k.Name];
            if (!k.Nimmt.All(z => z.Knoten is null || w.ContainsKey(z.Parameter))) return;
            var nr = k.Nimmt.SelectMany(z => z.Knoten is not null ? w[z.Parameter].Nr : z.Umgebung is null ? kopf.Nr : []).Distinct().Order().ToArray();
            bereit.Enqueue((k, k.Nimmt.Select(z => z.Umgebung is not null ? umgebung(pfad + k.Name, z) : z.Lies!(z.Knoten is null ? kopf.Wert : w[z.Parameter].Wert)).ToArray(), nr));
            w.Clear();
        }
        Guid Kennung(string knoten) => Herkunft.Ableite($"lauf:{lauf:N}:{knoten}:{zahl[knoten] = zahl.GetValueOrDefault(knoten) + 1}");
        async Task GibAsync(LaufKnoten k, Laufwert w)
        {
            await gib(new Laufausgabe(plan.Graph, k.Name, pfad + k.Name, w, Kennung(k.Name + "→"), kopf));
            var typ = w.Wert.GetType();
            if (plan.Ausgaenge.Any(a => a.Knoten == k.Name && a.Typ == typ)) hinaus.Add((typ, w));
            foreach (var z in plan.Knoten)
            {
                var ps = z.Nimmt.Where(p => p.Knoten == k.Name && p.Von == typ).ToList();
                if (ps.Count == 0) continue;
                foreach (var p in ps) da[z.Name][p.Parameter] = w;
                Pruefe(z);
            }
        }
    }
}
