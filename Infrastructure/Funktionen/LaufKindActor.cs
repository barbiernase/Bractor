using Abstractions;
using Infrastructure.Lebenszyklus;
using Infrastructure.Testlauf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Proto;

namespace Infrastructure.Funktionen;

/// <summary>
/// Ein Kind, das einen ganzen LAUF rechnet (docs/04 §4.4b): je Funktion des Graphen eine Aktivierung (eigene Konfig, eigene Technik), ein Lauf zugleich. Eine Funktion, die wirft, versucht es, so oft
/// ihr Knoten sagt, noch einmal; danach ist der Lauf gescheitert. Hinaus kommt ein Wert nur über die Übersetzungen an seinem Knoten, ein Hinweis geht dazu an die Akteure, die ihn hören.
/// </summary>
public sealed class LaufKindActor(GraphInstanz instanz, IServiceProvider dienste, Uebersetzungen uebersetzungen, Kettenausgang ausgang, ILogger? logger = null) : RahmenActor(logger)
{
    private readonly LaufPlan _plan = instanz.Graph.Lauf!;
    private readonly Dictionary<string, FunktionsAktivierung> _aktivierungen = new(StringComparer.Ordinal);

    protected override async Task BeginneAsync(IContext context)
    {
        foreach (var (pfad, k) in _plan.Funktionen())
        {
            var a = _aktivierungen[pfad] = new FunktionsAktivierung(dienste, (sp, _) => k.Baue!(sp), name: k.Funktion, knoten: new KnotenKontext(instanz.Name, pfad, OhneWerte(k, instanz.Konfig(pfad))));
            await a.BeginneAsync();
        }
    }

    protected override async ValueTask FreigebenAsync()
    {
        foreach (var a in _aktivierungen.Values) await a.DisposeAsync();
        _aktivierungen.Clear();
    }

    /// <summary>Die Konfig des Knotens ohne die Werte seiner Parameter: für die Bindung seiner Konfig-Records wären sie unbekannt.</summary>
    internal static KnotenKonfig OhneWerte(LaufKnoten k, KnotenKonfig von)
    {
        var parameter = k.Nimmt.Where(z => z.Umgebung is not null).Select(z => z.Parameter).ToHashSet(StringComparer.Ordinal);
        return parameter.Count == 0 ? von : new KnotenKonfig
        {
            Wiederholungen = von.Wiederholungen, Parallel = von.Parallel, Warteschlange = von.Warteschlange, Vorwaermen = von.Vorwaermen, Zeitlimit = von.Zeitlimit, Technik = von.Technik,
            Werte = von.Werte.Where(w => !parameter.Contains(w.Key.Split(':')[0])).ToDictionary(w => w.Key, w => w.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>Der Wert eines Parameters aus der Umgebung; fehlt er oder passt er nicht, ist es ein Boot-Fehler (geprüft beim Start).</summary>
    internal static object? Umgebungswert(GraphInstanz instanz, string pfad, LaufZufluss z) => z.Umgebung!(new ConfigurationBuilder().AddInMemoryCollection(
        instanz.Konfig(pfad).Werte.Select(w => new KeyValuePair<string, string?>(instanz.Ort(pfad) + ":" + w.Key, w.Value))).Build().GetSection(instanz.Ort(pfad)));

    protected override Task BehandleAsync(IContext context)
    {
        if (context.Message is not KindRechne r) return Task.CompletedTask;
        var (parent, selbst) = (context.Parent, context.Self);
        Neben(context, ct => LaufeAsync(r.Aufruf, ct), t =>
        {
            var fehler = t.Exception?.GetBaseException();
            var knoten = t.Exception?.InnerExceptions.OfType<LaufFehler>().FirstOrDefault()?.Knoten;
            if (t.IsFaulted) logger?.LogWarning(fehler, "[Funktionen] {Instanz}: Lauf {Kennung} gescheitert an {Knoten}", instanz.Name, r.Aufruf.Kennung, knoten);
            if (parent is not null) context.Send(parent, new KindFertig(r.Aufruf.Kennung, t.IsFaulted ? fehler!.Message : t.IsCanceled ? "abgebrochen (Stopp)" : null, selbst, [], Knoten: knoten));
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }

    private async Task LaufeAsync(KnotenAufruf a, CancellationToken ct)
    {
        using var akteur = Akteure.AkteurHerkunft.Aus(a.Kontext.Akteur);
        var ursache = a.Kontext.Ursache ?? Spur.Ursache(a.Kontext.Stream, a.Kontext.Version);
        var m = Mitschrift.Aktuell;
        var warten = new List<Task>();
        // Die Kennungen leiten aus dem Kopf ab, nicht aus dem Versuch.
        await new Graphlauf((pfad, k, werte, kennung, nr) => RechneAsync(a, m, pfad, k, werte, kennung, nr, ursache, ct), x => GibAsync(a, m, x, ursache, warten, ct), (pfad, z) => Umgebungswert(instanz, pfad, z))
            .LaufeAsync(_plan, new Laufwert(a.Nachricht, m is null ? [] : [m.VonDraussen(a.Kontext.Kopf, a.Nachricht, a.Kontext.Akteur)]), a.Kontext.Kopf, ct);
        await Task.WhenAll(warten);
    }

    private async Task<IReadOnlyList<Laufwert>> RechneAsync(KnotenAufruf a, Mitschrift? m, string pfad, LaufKnoten k, object?[] werte, Guid kennung, long[] nr, string ursache, CancellationToken ct)
    {
        var (wirker, konfig) = (WirkerId.FuerKnoten(instanz.Name, pfad), instanz.Konfig(pfad));
        using var spur = Spur.Von(ursache, wirker);
        var herkunft = new Herkunft(a.Kontext.Stream, a.Kontext.Version, a.Kontext.Zeit, ImAuftrag.IstAkteur(a.Kontext.Akteur) ? a.Kontext.Akteur : null, $"lauf:{kennung:N}");
        var hoechstens = konfig.Wiederholungen > 0 ? konfig.Wiederholungen : FunktionsOrtKonfig.StandardWiederholungen;
        for (var versuch = 0; ; versuch++)
        {
            var schritt = m?.Beginne(wirker, a.Kontext.Kopf, nr, null) ?? 0;
            using var abbruch = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (konfig.Zeitlimit > TimeSpan.Zero) abbruch.CancelAfter(konfig.Zeitlimit);
            try
            {
                // Erst alles rechnen, dann weitergeben: Scheitert ein Strom in der Mitte, kommt nichts doppelt an.
                var aus = new List<object>();
                await foreach (var x in k.Rechne!(_aktivierungen[pfad].Umsetzung, werte, herkunft, abbruch.Token).WithCancellation(abbruch.Token)) aus.Add(x);
                var nummern = m?.Beende(schritt, null, null, aus.Select(x => new Hinaus(x)).ToList());
                return aus.Select((x, i) => new Laufwert(x, nummern is null ? [] : [nummern[i]])).ToList();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var grund = e is OperationCanceledException ? new TimeoutException($"länger als {konfig.Zeitlimit}") : e;
                m?.Beende(schritt, null, null, [], Ergebnis.Fehler, grund.Message);
                if (versuch >= hoechstens || grund is NotImplementedException) throw new LaufFehler(pfad, grund);
                await Task.Delay(Kettenausgang.Pause(versuch), ct);
            }
        }
    }

    private async Task GibAsync(KnotenAufruf a, Mitschrift? m, Laufausgabe x, string ursache, List<Task> warten, CancellationToken ct)
    {
        if (x.Wert.Wert is ITransientEvent h) ausgang.Hinweis(h, x.Kennung, a.Kontext, ursache);
        foreach (var u in uebersetzungen.AmKnoten(x.Graph, x.Knoten, x.Wert.Wert.GetType()))
        {
            var (ort, wirker) = (instanz.Name + "/" + u.Name, WirkerId.FuerUebersetzung(u.Name));
            using var spur = Spur.Von(ursache, wirker);
            var schritt = m?.Beginne(wirker, null, x.Wert.Nr, null) ?? 0;
            object befehl;
            try { befehl = u.AmKnoten!(x.Wert.Wert, x.Kopf.Wert, new Herkunft(a.Kontext.Stream, a.Kontext.Version, a.Kontext.Zeit, a.Kontext.Akteur, $"{wirker}:{x.Kennung:N}")); }
            catch (Exception e)
            {
                m?.Beende(schritt, null, null, [], Ergebnis.Fehler, e.Message);
                throw new LaufFehler(x.Pfad, e);
            }
            var id = befehl is IAggregatCommand c ? Kettenvertrag.Befehl(x.Kennung, ort, 0, c) : Kettenvertrag.Ausgabe(x.Kennung, ort, 0);
            m?.Beende(schritt, null, null, [new Hinaus(befehl, CommandId: id)]);
            if (befehl is IAggregatCommand cmd) await ausgang.SendeAsync(ort, cmd, id, a.Kontext, ct);
            else ausgang.ZuFremdemKopf(ort, (ICommand)befehl, id, a.Kontext, warten, ct);
        }
    }
}
