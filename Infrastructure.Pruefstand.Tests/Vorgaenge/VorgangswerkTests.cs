using Abstractions;
using FluentAssertions;
using Infrastructure.Emit;
using Infrastructure.Vorgaenge;
using Xunit;

namespace Infrastructure.Pruefstand.Vorgaenge;

/// <summary>
/// Ein Vorgang ohne Datenbank: das Log ist eine Liste, die Aggregate entscheiden mit einem Lambda und kennen ihre Inbox. Geprüft wird vor allem, was über Abstürze hinweg gelten muss: Jeder Aufruf
/// nach draußen kann der letzte sein, davor oder danach.
/// </summary>
public class VorgangswerkTests
{
    public sealed class Platz : IState { public int Version { get; set; } public Guid Id { get; set; } }
    private sealed record Halte(Id<Platz> AggregateId, string Was = "") : ICommand<Platz>;
    private sealed record GibFrei(Id<Platz> AggregateId, string Was = "") : ICommand<Platz>;
    private sealed record Angefragt : IEvent;
    private sealed record Gehalten : IEvent;
    private sealed record Bezahlt : IEvent;
    private sealed record Storniert : IEvent;
    private sealed record Frei : IEvent;
    // Eine Ablehnung reist als Text in den Verlauf, über die generierten Tabellen: also ein Hinweis der Beispielanwendung.
    private static readonly IEvent Voll = new Domain.Modell.ModellExistiertBereits(new(Guid.Parse("00000000-0000-0000-0000-0000000000aa")));

    private static readonly Guid Reise = Guid.Parse("00000000-0000-0000-0000-000000000001"), A = Guid.Parse("00000000-0000-0000-0000-00000000000a"), Z = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Kennung = Vorgangswerk.Kennung("Buchung", Reise, 1);

    private sealed class Absturz : Exception;

    /// <summary>Was einen Absturz überlebt: Log, Verzeichnis, Aggregate.</summary>
    private sealed class Welt : IEventStoreRepository, IVorgangsverzeichnis
    {
        public readonly List<EventEnvelope> Log = [];
        private readonly Dictionary<(Guid, Guid), int> _beteiligt = new();
        private readonly Dictionary<Guid, bool> _inbox = new();
        public readonly List<string> Gewirkt = [];
        public Vorgangsende? Ende;
        /// <summary>Command (Name:Was) → was sein Aggregat entscheidet: Events ins Log bzw. eine Ablehnung.</summary>
        public readonly Dictionary<string, IEvent[]> Decide = new();
        /// <summary>Danach geschieht das von selbst (ein Mensch, eine Frist).</summary>
        public readonly Dictionary<string, (Guid Strom, IEvent Event)> Danach = new();
        public int Schritt, StirbtBei = -1;

        private void Vielleicht() { if (Schritt++ == StirbtBei) { StirbtBei = -1; throw new Absturz(); } }
        public void Geschieht(Guid strom, IEvent e) => Log.Add(new EventEnvelope { AggregateId = strom, AggregateVersion = Kopf(strom) + 1, Payload = e, UserId = "Kundin", CorrelationId = "k", AggregateType = "x" });
        private int Kopf(Guid s) => Log.Count(e => e.AggregateId == s);

        public Task AppendEventsAsync(Guid id, int erwartet, IReadOnlyList<IEvent> events, string? k = null, string? c = null, string? t = null, string? a = null, IReadOnlyList<Beilage>? b = null)
        {
            Vielleicht();
            if (Kopf(id) != erwartet) throw new ConcurrencyException($"{Kopf(id)} statt {erwartet}");
            foreach (var e in events) Geschieht(id, e);
            Vielleicht();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<EventEnvelope>> ReadStreamAsync(Guid s, int ab, CancellationToken ct) => Task.FromResult<IReadOnlyList<EventEnvelope>>(Log.Where(e => e.AggregateId == s && e.AggregateVersion >= ab).ToList());
        public Task<IReadOnlyDictionary<int, long>> SequenzenAsync(Guid s, int ab, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, long>>(Log.Select((e, i) => (e, i)).Where(x => x.e.AggregateId == s && x.e.AggregateVersion >= ab).ToDictionary(x => x.e.AggregateVersion, x => (long)x.i));
        public Task<TState?> LoadStateAsync<TState>(Guid id) where TState : class, IState, new() => throw new NotSupportedException();
        public Task<PartitionsSeite> ReadPartitionAsync(long n, int p, int ps, IReadOnlyCollection<string>? t, IReadOnlyCollection<long> a, int l, CancellationToken ct) => throw new NotSupportedException();

        public Task BeginneAsync(string v, Guid k, Guid s, int version, CancellationToken ct) { _beteiligt.TryAdd((k, s), version); return Task.CompletedTask; }
        public Task<(Guid Strom, int Version)?> AnfangAsync(Guid k, CancellationToken ct) => Task.FromResult<(Guid, int)?>((Reise, 1));
        public Task<int> BeteiligeAsync(Guid k, Guid s, int ab, CancellationToken ct) { Vielleicht(); _beteiligt.TryAdd((k, s), ab); Vielleicht(); return Task.FromResult(_beteiligt[(k, s)]); }
        public Task<IReadOnlyList<(Guid Strom, int Ab)>> BeteiligteAsync(Guid k, CancellationToken ct) => Task.FromResult<IReadOnlyList<(Guid, int)>>(_beteiligt.Select(b => (b.Key.Item2, b.Value)).ToList());
        public Task<IReadOnlyList<Guid>> HoererAsync(string v, Guid s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> OffeneAsync(string v, CancellationToken ct) => throw new NotSupportedException();
        public Task BeendeAsync(Guid k, Vorgangsende e, CancellationToken ct) { Vielleicht(); Ende = e; return Task.CompletedTask; }

        public Task<EmitAntwort> GibAsync(IAggregatCommand c, Guid id, Guid korrelation, CancellationToken ct)
        {
            Vielleicht();
            // Wie die echte Inbox: eine Wiederholung wirkt nicht noch einmal, und zu einer Ablehnung weiß sie den Grund nicht mehr.
            if (_inbox.TryGetValue(id, out var nein)) return Task.FromResult(new EmitAntwort(nein ? EmitAusgang.Abgelehnt : EmitAusgang.Zugestellt, []));
            var name = c switch { Halte h => "Halte:" + h.Was, GibFrei g => "GibFrei:" + g.Was, _ => "?" };
            Gewirkt.Add(name);
            var aus = Decide.GetValueOrDefault(name, []);
            nein = _inbox[id] = aus is [ITransientEvent];
            if (!nein) foreach (var e in aus) Geschieht(c.Ziel, e);
            if (Danach.TryGetValue(name, out var d)) Geschieht(d.Strom, d.Event);
            Vielleicht();
            return Task.FromResult(nein ? new EmitAntwort(EmitAusgang.Abgelehnt, [], aus[0]) : new EmitAntwort(EmitAusgang.Zugestellt, []));
        }
    }

    private static Schritt<Halte, GibFrei> Schritt(Guid ziel, string was) => (new Halte(new(ziel), was), new GibFrei(new(ziel), was));
    private static Zeilenplan Auf<T>(params IAusgabe[] gibt) => new(false, [typeof(T)], (_, _) => gibt);
    private static Zeilenplan Beginnt(params IAusgabe[] gibt) => new(true, [typeof(Angefragt)], (_, _) => gibt);
    private static Vorgangsplan Plan(params Zeilenplan[] zeilen) => new("Buchung", typeof(Angefragt), zeilen);

    /// <summary>Läuft, bis er ruht; nach einem Absturz mit einer neuen Aktivierung, die nur kennt, was in der Welt steht.</summary>
    private static async Task<Welt> Laufe(Vorgangsplan plan, Action<Welt> richteEin, int stirbtBei = -1)
    {
        var w = new Welt { StirbtBei = stirbtBei };
        richteEin(w);
        w.Geschieht(Reise, new Angefragt());
        await w.BeginneAsync("Buchung", Kennung, Reise, 1, default);
        while (true)
            try { (await new Vorgangswerk(plan, null, Kennung, w, w, w.GibAsync).LaufAsync(default)).Should().BeTrue(); return w; }
            catch (Absturz) { }
    }

    /// <summary>Derselbe Lauf, abgestürzt an jeder Stelle einmal: Am Ende muss dasselbe dastehen, und jeder Command hat einmal gewirkt.</summary>
    private static async Task<Welt> UeberlebtJedenAbsturz(Vorgangsplan plan, Action<Welt> richteEin, params string[] gewirkt) => await UeberlebtJedenAbsturz(false, plan, richteEin, gewirkt);
    private static async Task<Welt> UeberlebtJedenAbsturz(bool zugleich, Vorgangsplan plan, Action<Welt> richteEin, params string[] gewirkt)
    {
        var glatt = await Laufe(plan, richteEin);
        glatt.Gewirkt.Should().Equal(gewirkt);
        for (var i = 0; i < glatt.Schritt; i++)
        {
            var w = await Laufe(plan, richteEin, i);
            // Was zugleich an verschiedene Ziele hinausgeht, hat keine Reihenfolge.
            string[] Sortiert(IEnumerable<string> l) => zugleich ? [.. l.Order(StringComparer.Ordinal)] : [.. l];
            Sortiert(w.Gewirkt).Should().Equal(Sortiert(gewirkt), $"nach einem Absturz an Stelle {i} von {glatt.Schritt}");
            w.Ende.Should().Be(glatt.Ende, $"nach einem Absturz an Stelle {i}");
            w.StirbtBei.Should().Be(-1);
        }
        return glatt;
    }

    [Fact]
    public async Task Er_ruft_hoert_ruft_weiter_und_schliesst_ab()
    {
        var w = await UeberlebtJedenAbsturz(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(Schritt(Z, "2")), Auf<Bezahlt>(new Fertig())),
            w => { w.Decide["Halte:1"] = [new Gehalten()]; w.Decide["Halte:2"] = [new Bezahlt()]; }, "Halte:1", "Halte:2");
        w.Ende.Should().Be(Vorgangsende.Abgeschlossen);
        w.Log.Where(e => e.AggregateId == Kennung).Select(e => e.Payload.GetType().Name).Should().StartWith(["VorgangBegonnen", "VorgangSchritt"]).And.EndWith("VorgangBeendet");
    }

    [Fact]
    public async Task Bricht_es_ab_gehen_die_Rueck_Commands_hinaus_der_letzte_zuerst()
    {
        var w = await UeberlebtJedenAbsturz(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(Schritt(Z, "2")), Auf<Bezahlt>(new Halte(new(Z), "ohne Zurück")), Auf<Storniert>(new Abbruch())),
            w => { w.Decide["Halte:1"] = [new Gehalten()]; w.Decide["Halte:2"] = [new Bezahlt()]; w.Danach["Halte:ohne Zurück"] = (Z, new Storniert()); w.Decide["GibFrei:2"] = [new Frei()]; },
            "Halte:1", "Halte:2", "Halte:ohne Zurück", "GibFrei:2", "GibFrei:1");
        w.Ende.Should().Be(Vorgangsende.Zurueckgenommen);
        w.Log[^1].Payload.Should().Be(new VorgangBeendet(Vorgangsende.Zurueckgenommen, "Storniert"));
    }

    [Fact]
    public async Task Eine_Ablehnung_ohne_eigene_Zeile_heisst_Abbruch_und_hat_nichts_zurueckzunehmen()
    {
        var w = await UeberlebtJedenAbsturz(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(Schritt(Z, "2")), Auf<Bezahlt>(new Fertig())),
            w => { w.Decide["Halte:1"] = [new Gehalten()]; w.Decide["Halte:2"] = [Voll]; }, "Halte:1", "Halte:2", "GibFrei:1");
        w.Log[^1].Payload.Should().Be(new VorgangBeendet(Vorgangsende.Zurueckgenommen, nameof(Domain.Modell.ModellExistiertBereits)));
    }

    [Fact]
    public async Task Eine_Ablehnung_mit_eigener_Zeile_ist_ein_anderer_Weg_und_ihr_Inhalt_uebersteht_den_Neustart()
    {
        // Die zweite Zeile braucht die Ablehnung und ein späteres Event: dazwischen liegt eine neue Aktivierung.
        IEvent? gesehen = null;
        var plan = Plan(Beginnt(Schritt(A, "1")), new Zeilenplan(false, [Voll.GetType(), typeof(Bezahlt)], (l, _) => { gesehen = l.Da(Voll.GetType()); return [new Fertig()]; }));
        var w = await Laufe(plan, w => w.Decide["Halte:1"] = [Voll]);
        w.Ende.Should().BeNull("er wartet noch");
        w.Geschieht(A, new Bezahlt());
        await new Vorgangswerk(plan, null, Kennung, w, w, w.GibAsync).LaufAsync(default);
        w.Ende.Should().Be(Vorgangsende.Abgeschlossen);
        gesehen.Should().Be(Voll);
    }

    [Fact]
    public async Task Lehnt_ein_Aggregat_das_Zurueck_ab_ist_er_in_Klaerung()
    {
        var w = await Laufe(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(Schritt(Z, "2")), Auf<Bezahlt>(new Abbruch())),
            w => { w.Decide["Halte:1"] = [new Gehalten()]; w.Decide["Halte:2"] = [new Bezahlt()]; w.Decide["GibFrei:2"] = [Voll]; });
        w.Gewirkt.Should().Equal("Halte:1", "Halte:2", "GibFrei:2");
        w.Ende.Should().Be(Vorgangsende.InKlaerung);
    }

    [Fact]
    public async Task Hinter_der_Grenze_geht_nichts_mehr_zurueck()
    {
        var w = await UeberlebtJedenAbsturz(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(new KeinZurueck(), Schritt(Z, "2")), Auf<Bezahlt>(new Abbruch())),
            w => { w.Decide["Halte:1"] = [new Gehalten()]; w.Decide["Halte:2"] = [new Bezahlt()]; }, "Halte:1", "Halte:2");
        w.Ende.Should().Be(Vorgangsende.InKlaerung);
    }

    [Fact]
    public async Task Zwei_zugleich_und_erst_wenn_beide_da_sind_geht_es_weiter_einmal()
    {
        var w = await UeberlebtJedenAbsturz(true, Plan(Beginnt(Schritt(A, "1"), Schritt(Z, "2")), new Zeilenplan(false, [typeof(Gehalten), typeof(Bezahlt), typeof(Angefragt)], (_, _) => [Schritt(A, "3")]), Auf<Frei>(new Fertig())),
            w => { w.Decide["Halte:1"] = [new Gehalten(), new Gehalten()]; w.Decide["Halte:2"] = [new Bezahlt()]; w.Decide["Halte:3"] = [new Frei()]; }, "Halte:1", "Halte:2", "Halte:3");
        w.Ende.Should().Be(Vorgangsende.Abgeschlossen);
    }

    [Fact]
    public async Task Was_an_einem_Beteiligten_vorher_geschah_geht_ihn_nichts_an()
    {
        var w = await Laufe(Plan(Beginnt(Schritt(A, "1")), Auf<Storniert>(new Abbruch()), Auf<Gehalten>(new Fertig())), w => { w.Geschieht(A, new Storniert()); w.Decide["Halte:1"] = [new Gehalten()]; });
        w.Ende.Should().Be(Vorgangsende.Abgeschlossen);
    }

    [Fact]
    public async Task Ohne_Antwort_bleibt_der_Schritt_offen_und_geht_mit_derselben_Id_noch_einmal_hinaus()
    {
        var (w, ids, stumm) = (new Welt(), new List<Guid>(), true);
        w.Decide["Halte:1"] = [new Gehalten()];
        w.Geschieht(Reise, new Angefragt());
        await w.BeginneAsync("Buchung", Kennung, Reise, 1, default);
        var werk = new Vorgangswerk(Plan(Beginnt(Schritt(A, "1")), Auf<Gehalten>(new Fertig())), null, Kennung, w, w, (c, id, k, ct) => { ids.Add(id); return stumm ? Task.FromResult(EmitAntwort.Unbekannt) : w.GibAsync(c, id, k, ct); });
        (await werk.LaufAsync(default)).Should().BeFalse();
        w.Ende.Should().BeNull();
        stumm = false;
        (await werk.LaufAsync(default)).Should().BeTrue();
        ids.Distinct().Should().HaveCount(1);
        w.Ende.Should().Be(Vorgangsende.Abgeschlossen);
    }

    [Fact]
    public async Task Wirft_eine_Zeile_ist_er_in_Klaerung_denn_Warten_hilft_nicht()
    {
        var w = await Laufe(Plan(Beginnt(Schritt(A, "1")), new Zeilenplan(false, [typeof(Gehalten)], (_, _) => throw new InvalidOperationException("kaputt"))), w => w.Decide["Halte:1"] = [new Gehalten()]);
        w.Log[^1].Payload.Should().Be(new VorgangBeendet(Vorgangsende.InKlaerung, "Gehalten: kaputt"));
    }
}
