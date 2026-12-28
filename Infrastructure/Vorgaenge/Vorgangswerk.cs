using System.Text;
using System.Text.Json;
using Abstractions;
using Infrastructure.Emit;
using Infrastructure.Komposition;
using Infrastructure.Testlauf;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Vorgaenge;

/// <summary>
/// EIN VORGANG (docs/04 §4.4a), ausgeführt nur anhand seines Plans. Sein Verlauf steht in einem eigenen Stream im Log; alles hier Gemerkte entsteht daraus. Die Reihenfolge ist immer:
/// erst ins Log, dann hinaus. Was hinausging, geht nach einem Absturz mit derselben Command-Id noch einmal hinaus, und die Inbox des Ziels lässt es einmal wirken.
/// <list type="bullet">
/// <item><b>Hören:</b> Er liest die Streams seiner Beteiligten, je ab dem, was er schon kennt; mehrere in der Reihenfolge des Logs. Beteiligt ist das Aggregat des Start-Events (ab ihm) und jedes,
///   das er ruft (ab seinem Stand davor): was dort früher geschah, geht ihn nichts an.</item>
/// <item><b>Eine Ablehnung</b> steht in keinem Log; sie kommt als Antwort auf den Command und wird deshalb hier vermerkt.</item>
/// <item><b>Zurück</b> geht es, wenn alles Hinausgegangene entschieden ist: die Rück-Commands einzeln, der letzte Schritt zuerst. Lehnt ein Aggregat ab, ist der Vorgang in Klärung.</item>
/// </list>
/// Nicht für zwei Threads: sein Actor ruft einen Durchlauf nach dem anderen.
/// </summary>
/// <param name="gib">Schickt einen Command an sein Aggregat und sagt, wie es entschied.</param>
public sealed class Vorgangswerk(Vorgangsplan plan, object? werte, Guid kennung, IEventStoreRepository log, IVorgangsverzeichnis verzeichnis,
    Func<IAggregatCommand, Guid, Guid, CancellationToken, Task<EmitAntwort>> gib, ILogger? logger = null)
{
    public static Guid Kennung(string vorgang, Guid strom, int version) => Herkunft.Ableite($"vorgang:{vorgang}:{strom:N}:{version}");
    public static Guid BefehlsId(Guid kennung, int nr, bool ruecknahme) => Herkunft.Ableite($"vorgang:{kennung:N}:{nr}:{(ruecknahme ? "zurueck" : "hin")}");

    private sealed class Stufe(VorgangSchritt s, string? akteur, int version)
    {
        public int Nr => s.Nr;
        public IAggregatCommand Hin => s.Hin;
        public IAggregatCommand? Zurueck => s.Zurueck;
        /// <summary>In wessen Auftrag, und wo der Schritt im Verlauf steht (die Ursache des Commands).</summary>
        public string? Akteur => akteur;
        public int Version => version;
        public bool Entschieden, Abgelehnt, Zurueckgenommen;
    }

    /// <summary>Etwas, das er gehört hat: ein Event aus einem Stream oder eine Ablehnung als Antwort.</summary>
    private sealed record Gehoert(IEvent Event, Guid Strom, int Version, DateTimeOffset Zeit, string? Akteur, long Nr);

    /// <summary>Was der Verlauf bis hierher ergibt.</summary>
    private sealed class Lage
    {
        public int Version;
        public string? Korrelation;
        public Gehoert Zuletzt = null!;
        public readonly Dictionary<Type, Gehoert> Da = new();
        /// <summary>Je Beteiligtem, bis wohin er ihn kennt.</summary>
        public readonly Dictionary<Guid, int> Beteiligte = new();
        public readonly List<Stufe> Stufen = new();
        /// <summary>Zeilen, die auf mehreres warteten und schon dran waren: sie kommen einmal.</summary>
        public readonly HashSet<Zeilenplan> Gebuendelt = new(ReferenceEqualityComparer.Instance);
        public bool Grenze;
        public string? Rueckweg;
        public VorgangBeendet? Ende;
        public bool Laeuft => Rueckweg is null && Ende is null;
    }

    /// <summary>Der Stand, wie ihn der Testlauf zeigt.</summary>
    public sealed record Stand(string Vorgang, string? Grund, IReadOnlyList<string> Hinausgegangen);

    private readonly Type[] _hoert = plan.Zeilen.SelectMany(z => z.Wenn).Where(t => t != plan.Start && !typeof(ITransientEvent).IsAssignableFrom(t)).Distinct().ToArray();
    private readonly string _wirker = WirkerId.FuerVorgang(plan.Name);
    private Lage? _l;
    /// <summary>Der mitgeschriebene Schritt, in dem er umkehrte: Der erste Rück-Command gehört noch dazu.</summary>
    private long _umkehr;

    /// <summary>Tut, was zu tun ist, bis er nur noch wartet. False: Ein Command blieb ohne Antwort, der nächste Weckruf oder Takt schickt ihn noch einmal.</summary>
    public async Task<bool> LaufAsync(CancellationToken ct)
    {
        try
        {
            if ((_l ??= await LadeAsync(ct)) is not { } l) return true;
            var ohneAntwort = new HashSet<int>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var weiter = await SchickeAsync(l, ohneAntwort, ct);
                if (l.Laeuft) weiter |= await HoereAsync(l, ct);
                if (l is { Rueckweg: not null, Ende: null } && l.Stufen.All(s => s.Entschieden) && ohneAntwort.Count == 0) weiter |= await GehZurueckAsync(l, ohneAntwort, ct);
                if (!weiter) break;
            }
            if (l.Ende is { } e && l.Stufen.All(s => s.Entschieden)) await verzeichnis.BeendeAsync(kennung, e.Ende, ct);
            return ohneAntwort.Count == 0;
        }
        catch { _l = null; throw; }         // was gemerkt war, kann vom Verlauf abweichen: neu lesen
    }

    // ── Der Verlauf ──

    private async Task<Lage?> LadeAsync(CancellationToken ct)
    {
        if (await verzeichnis.AnfangAsync(kennung, ct) is not { } anfang) return null;
        var start = await LiesAsync(anfang.Strom, anfang.Version, plan.Start.Name, ct);
        var l = new Lage { Korrelation = start.CorrelationId };
        foreach (var (strom, ab) in await verzeichnis.BeteiligteAsync(kennung, ct)) l.Beteiligte[strom] = ab;
        var verlauf = await log.ReadStreamAsync(kennung, 0, ct);
        if (verlauf.Count == 0) { await NimmAsync(l, Aus(start), new VorgangBegonnen(plan.Name, anfang.Strom, anfang.Version), ct); return l; }
        foreach (var v in verlauf)
        {
            l.Version = v.AggregateVersion;
            switch (v.Payload)
            {
                case VorgangBegonnen: Merke(l, Aus(start)); break;
                case VorgangGehoert g:
                    Merke(l, Aus(await LiesAsync(g.Strom, g.Version, g.Event, ct)));
                    l.Beteiligte[g.Strom] = Math.Max(l.Beteiligte.GetValueOrDefault(g.Strom), g.Version);
                    break;
                case VorgangEntschieden { Ruecknahme: false, Ablehnung: { } typ } e:
                    Falte(l, e, null);
                    Merke(l, new Gehoert(Hinweis(typ, e.Inhalt!), l.Stufen[e.Nr - 1].Hin.Ziel, 0, v.CreatedAtUtc, v.UserId, 0));
                    break;
                case { } p: Falte(l, p, v.UserId); break;
            }
        }
        return l;
    }

    private async Task<EventEnvelope> LiesAsync(Guid strom, int version, string typ, CancellationToken ct) =>
        (await log.ReadStreamAsync(strom, version, ct)).FirstOrDefault(e => e.AggregateVersion == version && e.Payload.GetType().Name == typ)
        ?? throw new InvalidOperationException($"{typ} {strom}:{version} steht nicht im Log.");

    private static Gehoert Aus(EventEnvelope e) =>
        new((IEvent)e.Payload, e.AggregateId, e.AggregateVersion, e.CreatedAtUtc, e.UserId, Mitschrift.Aktuell?.Event(e.AggregateId, e.AggregateVersion) ?? 0);

    /// <summary>Schreibt zusammen, was zusammengehört. Vorher sind die Neuen beteiligt: Was an ihnen ab jetzt geschieht, weckt ihn.</summary>
    private async Task SchreibeAsync(Lage l, IReadOnlyList<IEvent> neu, Gehoert anlass, CancellationToken ct)
    {
        foreach (var ziel in neu.OfType<VorgangSchritt>().Select(s => s.Hin.Ziel).Distinct().Where(z => !l.Beteiligte.ContainsKey(z)))
            l.Beteiligte[ziel] = await verzeichnis.BeteiligeAsync(kennung, ziel, await log.KopfAsync(ziel, ct), ct);
        using var spur = Spur.Von(Spur.Ursache(anlass.Strom, anlass.Version), _wirker);
        await log.AppendEventsAsync(kennung, l.Version, neu, l.Korrelation, aggregateType: plan.Name, akteur: anlass.Akteur);
        foreach (var p in neu) { l.Version++; Falte(l, p, anlass.Akteur); }
    }

    private static void Falte(Lage l, IMessagePayload p, string? akteur)
    {
        switch (p)
        {
            case VorgangSchritt s: l.Stufen.Add(new Stufe(s, akteur, l.Version)); break;
            case VorgangEntschieden { Ruecknahme: true } e: l.Stufen[e.Nr - 1].Zurueckgenommen = true; break;
            case VorgangEntschieden e: (l.Stufen[e.Nr - 1].Entschieden, l.Stufen[e.Nr - 1].Abgelehnt) = (true, e.Abgelehnt); break;
            case VorgangGrenze: l.Grenze = true; break;
            case VorgangRueckweg r: l.Rueckweg = r.Grund; break;
            case VorgangBeendet b: l.Ende = b; break;
        }
    }

    // ── Hören ──

    /// <summary>Worauf eine Zeile wartet. Das Start-Event ist immer da, darauf wartet niemand.</summary>
    private Type[] Warten(Zeilenplan z) => z.IstStart ? [plan.Start] : z.Wenn.Where(t => t != plan.Start).ToArray();

    /// <summary>Merkt sich das Event und sagt, welche Zeilen jetzt dran sind. <c>Taub</c>: Keine hört (noch) darauf.</summary>
    private (IReadOnlyList<Zeilenplan> Dran, bool Taub) Merke(Lage l, Gehoert g)
    {
        var typ = g.Event.GetType();
        l.Da[typ] = l.Zuletzt = g;
        var hoerer = plan.Zeilen.Where(z => Warten(z).Contains(typ) && !l.Gebuendelt.Contains(z)).ToList();
        var dran = hoerer.Where(z => Warten(z).All(l.Da.ContainsKey)).ToList();
        foreach (var z in dran.Where(z => Warten(z).Length > 1)) l.Gebuendelt.Add(z);
        return (dran, hoerer.Count == 0);
    }

    private async Task<bool> HoereAsync(Lage l, CancellationToken ct)
    {
        var neu = new List<(long Sequenz, EventEnvelope Event)>();
        var streams = 0;
        foreach (var (strom, bis) in l.Beteiligte.ToList())
        {
            var seite = await log.ReadStreamAsync(strom, bis + 1, ct);
            if (seite.Count == 0) continue;
            l.Beteiligte[strom] = seite.Max(e => e.AggregateVersion);
            var gehoert = seite.Where(e => _hoert.Contains(e.Payload.GetType())).ToList();
            if (gehoert.Count == 0) continue;
            var sequenzen = await log.SequenzenAsync(strom, bis + 1, ct);
            neu.AddRange(gehoert.Select(e => (sequenzen[e.AggregateVersion], e)));
            streams++;
        }
        foreach (var (_, e) in streams > 1 ? neu.OrderBy(x => x.Sequenz).ToList() : neu)
        {
            if (!l.Laeuft) break;
            await NimmAsync(l, Aus(e), new VorgangGehoert(e.AggregateId, e.AggregateVersion, e.Payload.GetType().Name), ct);
        }
        return neu.Count > 0;
    }

    /// <summary>Ein Event oder eine Ablehnung kommt an: Was die Zeilen daraufhin geben, steht im selben Append wie das Hören.</summary>
    private async Task NimmAsync(Lage l, Gehoert g, IEvent vermerk, CancellationToken ct)
    {
        var (m, vorher) = (Mitschrift.Aktuell, Zeige(l));
        var (dran, taub) = Merke(l, g);
        var ablehnung = g.Event is ITransientEvent;
        var eingang = dran.SelectMany(z => z.Wenn).Distinct().Select(t => l.Da[t].Nr).DefaultIfEmpty(g.Nr).Where(n => n > 0).Distinct().Order().ToArray();
        var schritt = m is not null && (dran.Count > 0 || ablehnung && taub) ? m.Beginne(_wirker, kennung, eingang, vorher) : 0;
        try
        {
            var folgen = ablehnung && taub ? Halt(l, g.Event.GetType().Name, l.Grenze) : Folgen(l, g, dran);
            await SchreibeAsync(l, [vermerk, .. folgen], g, ct);
            if (schritt > 0 && l is { Rueckweg: not null, Ende: null }) _umkehr = schritt;
            else if (schritt > 0) m!.Beende(schritt, null, Zeige(l), folgen.OfType<VorgangSchritt>().Select(s => new Hinaus(s.Hin, CommandId: BefehlsId(kennung, s.Nr, false))).ToList());
        }
        catch (Exception e)
        {
            if (schritt > 0) m!.Beende(schritt, null, vorher, [], Testlauf.Ergebnis.Fehler, e.Message);
            throw;
        }
    }

    private static List<IEvent> Halt(Lage l, string grund, bool grenze) => [grenze ? new VorgangBeendet(Vorgangsende.InKlaerung, grund) : new VorgangRueckweg(grund)];

    private List<IEvent> Folgen(Lage l, Gehoert g, IReadOnlyList<Zeilenplan> dran)
    {
        var aus = new List<IEvent>();
        if (dran.Count == 0) return aus;
        var lage = new Vorgangslage(kennung, t => l.Da[t].Event, t => l.Da[t].Strom, new Herkunft(g.Strom, g.Version, g.Zeit, g.Akteur, _wirker));
        var (grenze, fertig, nr) = (l.Grenze, false, l.Stufen.Count);
        foreach (var z in dran)
        {
            IReadOnlyList<IAusgabe> gibt;
            try { gibt = z.Gibt(lage, werte); }
            catch (Exception e)
            {
                // Er rechnet beim nächsten Mal dasselbe: Warten hilft nicht.
                logger?.LogError(e, "[Vorgang] {Vorgang} {Kennung}: {Event} lässt sich nicht verarbeiten — in Klärung", plan.Name, kennung, g.Event.GetType().Name);
                return [new VorgangBeendet(Vorgangsende.InKlaerung, $"{g.Event.GetType().Name}: {e.Message}")];
            }
            foreach (var a in gibt)
                switch (a)
                {
                    case Abbruch: aus.AddRange(Halt(l, g.Event.GetType().Name, grenze)); return aus;
                    case Fertig: fertig = true; break;
                    case KeinZurueck: if (!grenze) aus.Add(new VorgangGrenze()); grenze = true; break;
                    case ISchritt s: Hinaus(s.Hin, s.Zurueck); break;
                    case IAggregatCommand c: Hinaus(c, null); break;
                }
        }
        if (fertig) aus.Add(new VorgangBeendet(Vorgangsende.Abgeschlossen));
        return aus;

        void Hinaus(IAggregatCommand hin, IAggregatCommand? zurueck)
        {
            // Derselbe Command an dasselbe Ziel geht einmal hinaus.
            if (l.Stufen.Any(x => x.Hin.Equals(hin)) || aus.OfType<VorgangSchritt>().Any(x => x.Hin.Equals(hin))) return;
            aus.Add(new VorgangSchritt(++nr, hin, zurueck));
        }
    }

    // ── Schicken ──

    private async Task<EmitAntwort> GibAsync(Lage l, Stufe s, IAggregatCommand befehl, bool ruecknahme, CancellationToken ct)
    {
        using var spur = Spur.Von(Spur.Ursache(kennung, s.Version), _wirker);
        using var akteur = Akteure.AkteurHerkunft.Aus(s.Akteur);          // der Akteur der Kette reist mit
        return await gib(befehl, BefehlsId(kennung, s.Nr, ruecknahme), Guid.TryParse(l.Korrelation, out var k) ? k : kennung, ct);
    }

    /// <summary>Alles Offene: an verschiedene Ziele zugleich, an dasselbe in Reihenfolge.</summary>
    private async Task<bool> SchickeAsync(Lage l, HashSet<int> ohneAntwort, CancellationToken ct)
    {
        var offen = l.Stufen.Where(s => !s.Entschieden).GroupBy(s => s.Hin.Ziel).Where(g => !g.Any(s => ohneAntwort.Contains(s.Nr))).ToList();
        if (offen.Count == 0) return false;
        var antworten = await Task.WhenAll(offen.Select(async ziel =>
        {
            var da = new List<(Stufe Stufe, EmitAntwort Antwort)>();
            foreach (var s in ziel)
            {
                da.Add((s, await GibAsync(l, s, s.Hin, false, ct)));
                if (!da[^1].Antwort.Ausgang.IstEntschieden()) break;
            }
            return da;
        }));
        foreach (var (s, a) in antworten.SelectMany(x => x).OrderBy(x => x.Stufe.Nr))
        {
            if (!a.Ausgang.IstEntschieden()) { ohneAntwort.Add(s.Nr); continue; }
            var vermerk = Vermerk(s, a, false);
            if (a.Ausgang == EmitAusgang.Abgelehnt && l.Laeuft)
            {
                var g = new Gehoert(a.Ablehnung ?? new AntwortVerloren(), s.Hin.Ziel, 0, l.Zuletzt.Zeit, s.Akteur, Mitschrift.Aktuell?.Ablehnung(BefehlsId(kennung, s.Nr, false)) ?? 0);
                await NimmAsync(l, g, vermerk, ct);
            }
            else await SchreibeAsync(l, [vermerk], l.Zuletzt, ct);
        }
        return true;
    }

    /// <summary>Abgelehnt, aber die Antwort ging bei einem Absturz verloren: Das Ziel weiß nur noch, dass es ablehnte. Keine Zeile hört darauf, also heißt es Abbruch.</summary>
    private sealed record AntwortVerloren : ITransientEvent;

    private static VorgangEntschieden Vermerk(Stufe s, EmitAntwort a, bool ruecknahme) =>
        a.Ablehnung is { } h ? new(s.Nr, ruecknahme, true, Anwendung.WirePoly.EventDiskriminator(h), Schreibe(h)) : new(s.Nr, ruecknahme, a.Ausgang == EmitAusgang.Abgelehnt);

    private async Task<bool> GehZurueckAsync(Lage l, HashSet<int> ohneAntwort, CancellationToken ct)
    {
        var m = Mitschrift.Aktuell;
        long[] eingang = l.Zuletzt.Nr > 0 ? [l.Zuletzt.Nr] : [];
        var vorher = Zeige(l);
        if (l.Stufen.LastOrDefault(s => s is { Zurueck: not null, Abgelehnt: false, Zurueckgenommen: false }) is not { } s)
        {
            await SchreibeAsync(l, [new VorgangBeendet(Vorgangsende.Zurueckgenommen, l.Rueckweg)], l.Zuletzt, ct);
            Schreibe(vorher, Zeige(l), eingang);
            return true;
        }
        var id = BefehlsId(kennung, s.Nr, true);
        if (m?.Kennt(id) == false) Schreibe(vorher, Zeige(l, s), eingang, new Hinaus(s.Zurueck!, CommandId: id));
        var a = await GibAsync(l, s, s.Zurueck!, true, ct);
        if (!a.Ausgang.IstEntschieden()) { ohneAntwort.Add(s.Nr); return false; }
        vorher = Zeige(l, s);
        if (a.Ausgang != EmitAusgang.Abgelehnt) { await SchreibeAsync(l, [Vermerk(s, a, true)], l.Zuletzt, ct); return true; }
        await SchreibeAsync(l, [Vermerk(s, a, true), new VorgangBeendet(Vorgangsende.InKlaerung, a.Ablehnung?.GetType().Name ?? $"{s.Zurueck!.GetType().Name} abgelehnt")], l.Zuletzt, ct);
        Schreibe(vorher, Zeige(l), m?.Ablehnung(id) is > 0 and var nr ? [nr] : eingang);
        return true;

        void Schreibe(Stand vorher, Stand nachher, long[] ein, params Hinaus[] hinaus)
        {
            if (m is null) return;
            m.Beende(_umkehr > 0 ? _umkehr : m.Beginne(_wirker, kennung, ein, vorher), null, nachher, hinaus);
            _umkehr = 0;
        }
    }

    private static Stand Zeige(Lage l, Stufe? zurueck = null) => new(
        l.Ende is { } e ? e.Ende switch { Vorgangsende.Abgeschlossen => "abgeschlossen", Vorgangsende.Zurueckgenommen => "zurückgenommen", _ => "in Klärung" }
            : l.Rueckweg is not null ? "geht zurück" : l.Version == 0 ? "beginnt" : "läuft",
        l.Ende?.Grund ?? l.Rueckweg,
        [.. l.Stufen.Select(s => s.Hin.GetType().Name + (s.Abgelehnt ? " (abgelehnt)" : s.Zurueckgenommen || s == zurueck ? " (zurück)" : ""))]);

    private static string Schreibe(IEvent hinweis)
    {
        var puffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(puffer)) Anwendung.WirePoly.WriteEvent(w, hinweis);
        return Encoding.UTF8.GetString(puffer.WrittenSpan);
    }

    private static IEvent Hinweis(string diskriminator, string inhalt)
    {
        var r = new Utf8JsonReader(Encoding.UTF8.GetBytes(inhalt));
        r.Read();
        return Anwendung.WirePoly.ReadEvent(diskriminator, ref r);
    }
}
