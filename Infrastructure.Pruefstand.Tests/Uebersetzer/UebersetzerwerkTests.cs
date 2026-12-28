using Abstractions;
using FluentAssertions;
using Infrastructure.Funktionen;
using Infrastructure.Uebersetzer;
using Infrastructure.Wecken;
using Xunit;

namespace Infrastructure.Pruefstand.Uebersetzer;

/// <summary>„Wenn X, dann Y“ ohne Datenbank: das Log ist eine Liste, das Ziel eine Inbox. Geprüft wird, was über Abstürze hinweg gelten muss.</summary>
public class UebersetzerwerkTests
{
    private sealed record X(string Was) : IEvent;
    private sealed record Y(string Was, Guid Von) : ICommand;

    private sealed class Stand : ILeserStand
    {
        public long Position;
        public Task<long> PositionAsync(string u, CancellationToken ct) => Task.FromResult(Position);
        public Task SetzeAsync(string u, long p, CancellationToken ct) { Position = Math.Max(Position, p); return Task.CompletedTask; }
    }

    private readonly Stand _stand = new();
    private readonly List<PartitionsEvent> _log = new();
    private readonly List<(string Was, Guid Id)> _geschickt = new();
    private readonly HashSet<Guid> _inbox = new();
    private readonly List<string> _vermerkt = new();
    private long _gesetzt = long.MaxValue;
    private Func<string, bool> _entschieden = _ => true;

    private void Geschieht(string was, long? sequenz = null, int stelle = 0, string akteur = "Inspekteur")
    {
        var s = sequenz ?? _log.Count + 1;
        _log.Add(new PartitionsEvent(s, new EventEnvelope { AggregateId = new Guid((int)s, 0, 0, new byte[8]), AggregateVersion = 1, SubIndex = stelle, Payload = new X(was), UserId = akteur, AggregateType = "A" }));
    }

    /// <summary>Jeder Aufruf eine neue Aktivierung: was sie weiß, steht nur in der Position.</summary>
    private Task<int> Lauf(int seite = 100) => new Uebersetzerwerk(
        new UebersetzungPlan("X_Y_1", typeof(X), typeof(Y), (x, h) => ((X)x).Was == "kaputt" ? throw new InvalidOperationException("Feld fehlt") : new Y(((X)x).Was, h!.Stream)), _stand,
        (ab, _) => { var l = _log.Where(e => e.Sequenz > ab).OrderBy(e => e.Sequenz).ToList(); return Task.FromResult(new PartitionsSeite(l.Take(seite).ToList(), _gesetzt, l.Count > seite)); },
        (c, id, _, _) => { var was = ((Y)c).Was; _geschickt.Add((was, id)); _inbox.Add(id); return Task.FromResult(_entschieden(was)); },
        (_, grund, _) => { _vermerkt.Add(grund); return Task.CompletedTask; }).LaufAsync(CancellationToken.None);

    [Fact]
    public async Task Jedes_Event_wird_einmal_in_der_Reihenfolge_des_Logs_zum_Command()
    {
        Geschieht("a"); Geschieht("b"); Geschieht("c");
        (await Lauf(seite: 2)).Should().Be(3);
        (await Lauf()).Should().Be(0);
        _geschickt.Select(g => g.Was).Should().Equal("a", "b", "c");
        _geschickt.Select(g => g.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Alles_vor_der_Inbetriebnahme_loest_nichts_aus()
    {
        Geschieht("alt"); _stand.Position = 1; Geschieht("neu");
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal("neu");
    }

    [Fact]
    public async Task Bleibt_der_Ausgang_unbekannt_geht_derselbe_Command_noch_einmal_hinaus_und_spaetere_warten()
    {
        Geschieht("a"); Geschieht("b");
        _entschieden = was => was != "a";
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal("a");
        _entschieden = _ => true;
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal("a", "a", "b");
        _inbox.Should().HaveCount(2, "die Wiederholung trägt dieselbe Command-Id");
    }

    [Fact]
    public async Task Ein_Event_das_sich_nicht_uebersetzen_laesst_haelt_die_anderen_nicht_auf()
    {
        Geschieht("a"); Geschieht("kaputt"); Geschieht("b");
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal("a", "b");
        _vermerkt.Should().Equal("Feld fehlt");
    }

    [Fact]
    public async Task Hinter_dem_Horizont_wird_nichts_uebersetzt()
    {
        Geschieht("a"); Geschieht("b"); _gesetzt = 1;
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal(new[] { "a" }, "vor b könnte noch ein früheres Event sichtbar werden");
        _gesetzt = 2;
        await Lauf();
        _geschickt.Select(g => g.Was).Should().Equal("a", "b");
    }

    [Fact]
    public async Task Zwei_Events_aus_einem_geteilten_Upcast_tragen_verschiedene_Ids_auch_an_der_Seitengrenze()
    {
        Geschieht("a"); Geschieht("b1", 2, 0); Geschieht("b2", 2, 1);
        await Lauf(seite: 2);
        _geschickt.Select(g => g.Was).Should().Equal("a", "b1", "b2");
        _inbox.Should().HaveCount(3);
    }

    [Fact]
    public async Task Die_Herkunft_nennt_das_Aggregat_des_Events_und_der_Akteur_reist_mit()
    {
        Geschieht("a", akteur: "Inspekteur");
        string? akteur = null; Guid von = default;
        await new Uebersetzerwerk(new UebersetzungPlan("X_Y_1", typeof(X), typeof(Y), (x, h) => new Y("", h!.Stream)), _stand, (ab, _) => Task.FromResult(new PartitionsSeite(_log.Where(e => e.Sequenz > ab).ToList(), 99, false)),
            (c, _, _, _) => { akteur = ImAuftrag.Akteur; von = ((Y)c).Von; return Task.FromResult(true); }).LaufAsync(CancellationToken.None);
        akteur.Should().Be("Inspekteur");
        von.Should().Be(_log[0].Event.AggregateId);
    }
}
