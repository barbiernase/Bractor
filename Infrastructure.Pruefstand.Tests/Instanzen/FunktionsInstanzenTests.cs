using System;
using System.Collections.Generic;
using System.Linq;
using Abstractions;
using FluentAssertions;
using Infrastructure.Funktionen;
using Infrastructure.Umgebung;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using A = Infrastructure.Komposition.Anwendung;

namespace Infrastructure.Pruefstand.Instanzen;

/// <summary>
/// Die Boot-Prüfung der Instanzen der Funktionen ohne Eingang (docs/04 §4.7, <c>FunktionsInstanzen.Aus</c>) gegen die Beispielanwendung: eine Instanz nennt
/// eine Funktion ohne Eingang, die es gibt (hier den <c>Dateiwaechter</c> des Frameworks), jede ihrer Meldungen nimmt eine Übersetzung (nach dem Typ:
/// <c>DateiGefunden_LiesBild_1</c>), ihr Token gibt es und ein Akteur des Tokens darf, was die Übersetzung macht. Laufen tun sie im Rechnerdienst ihres
/// Rechners. Jeder Fehler ist ein Boot-Fehler mit der Instanz als Karte.
/// </summary>
public class FunktionsInstanzenTests
{
    private static readonly Dictionary<string, IReadOnlyList<string>> Tokens = new()
    {
        ["kamera"] = ["KameraSystem"], ["arbeitsplatz"] = ["Inspekteur", "KIOperator"],
    };

    private static FunktionsInstanzKonfig Linie(string funktion = "Dateiwaechter", string rechner = "linie-1", string token = "kamera") => new()
    {
        Funktion = funktion, Rechner = rechner, Token = token, Werte = { ["Pfad"] = "/bilder/linie1", ["Muster:0"] = "*.tiff" },
    };

    private static FunktionsInstanzen Aus(FunktionsInstanzKonfig f, string name = "linie1") =>
        FunktionsInstanzen.Aus(new Dictionary<string, FunktionsInstanzKonfig> { [name] = f }, A.Funktionen.Bausteine,
            new Uebersetzungen(A.Funktionen.Uebersetzungen), A.Akteure.Rechte, Tokens);

    private static void Scheitert(Func<FunktionsInstanzen> aus, string muster, string karte = "funktionsinstanz:linie1") =>
        FluentActions.Invoking(aus).Should().Throw<BootFehler>().WithMessage(muster).Which.Karte.Should().Be(karte);

    [Fact]
    public void Eine_Dateiwaechter_Instanz_bindet_Funktion_Uebersetzung_Akteur_Werte_und_Kontext()
    {
        var e = Aus(Linie()).Alle.Should().ContainSingle().Subject;
        e.Ort.Should().Be("linie1", "Schlüssel ihrer Ids und ihrer Spur: der Name der Instanz");
        e.Art.Name.Should().Be("Dateiwaechter");
        e.Art.Selbst.Should().NotBeNull("eine Funktion ohne Eingang rechnet von selbst");
        e.Akteur.Should().Be("KameraSystem", "der Akteur des Tokens, der darf, was die Übersetzung macht");
        e.Rechner.Should().Be("linie-1", "der Rechner der Instanz");
        e.Uebersetzungen.Keys.Should().Equal(typeof(DateiGefunden));
        e.Uebersetzungen[typeof(DateiGefunden)].Select(u => (u.Name, u.Aus)).Should().Equal(("DateiGefunden_LiesBild_1", typeof(Bildvorschau.Katalog.LiesBild)));
        e.Kontext.Should().Match<KnotenKontext>(k => k.Instanz == "eingang:linie1" && k.Knoten == "Dateiwaechter", "Technik-Wahl und Werte je Instanz");
        e.Kontext.Konfig.Werte.Should().Contain("Pfad", "/bilder/linie1").And.Contain("Muster:0", "*.tiff");
    }

    [Fact]
    public void Zwei_Instanzen_derselben_Funktion_laufen_nebeneinander()
    {
        var instanzen = new Dictionary<string, FunktionsInstanzKonfig> { ["linie2"] = Linie(rechner: "linie-2"), ["linie1"] = Linie() };
        FunktionsInstanzen.Aus(instanzen, A.Funktionen.Bausteine, new Uebersetzungen(A.Funktionen.Uebersetzungen), A.Akteure.Rechte, Tokens)
            .Alle.Select(e => (e.Ort, e.Rechner)).Should().Equal([("linie1", "linie-1"), ("linie2", "linie-2")], "geordnet, je Instanz ein Läufer");
    }

    [Fact]
    public void Eine_Funktion_die_es_nicht_gibt_oder_die_einen_Eingang_hat_kennt_der_Start_nicht()
    {
        Scheitert(() => Aus(Linie(funktion: "Kamerawaechter")), "*Kamerawaechter ist keine Funktion ohne Eingang*Dateiwaechter*");
        Scheitert(() => Aus(Linie(funktion: "Bildeinlesen")), "*Bildeinlesen ist keine Funktion ohne Eingang*", "funktionsinstanz:linie1");
    }

    [Fact]
    public void Eine_Meldung_ohne_Uebersetzung_gaebe_die_Instanz_nie_hinein()
        => Scheitert(() => Aus(Linie(funktion: "Taktgeber")), "*keine Übersetzung nimmt Takt*");

    [Fact]
    public void Das_Token_gibt_es_und_ein_Akteur_des_Tokens_darf_was_sie_hineingibt()
    {
        Scheitert(() => Aus(Linie(token: "fremd")), "*das Token „fremd“ gibt es nicht*");
        Scheitert(() => Aus(Linie(token: "")), "*kein Token*");
        Scheitert(() => Aus(Linie(token: "arbeitsplatz")), "*kein Akteur des Tokens arbeitsplatz darf, was sie hineingibt (LiesBild)*");
    }

    [Fact]
    public void Ohne_Tor_gibt_der_Akteur_hinein_der_darf()
        => FunktionsInstanzen.Aus(new Dictionary<string, FunktionsInstanzKonfig> { ["linie1"] = Linie(token: "") }, A.Funktionen.Bausteine,
                new Uebersetzungen(A.Funktionen.Uebersetzungen), A.Akteure.Rechte, tokens: null)
            .Alle.Single().Akteur.Should().Be("KameraSystem", "ohne Tor gilt der Akteur, der darf, was die Übersetzung macht");

    [Fact]
    public void Eine_Instanz_laeuft_auf_ihrem_Rechner_auch_ausserhalb_des_Backends()
        => Aus(Linie(rechner: "linie-9")).Alle.Single().Rechner.Should().Be("linie-9", "der Rechnerdienst dieses Rechners trägt sie");

    [Fact]
    public void Die_Werte_einer_Instanz_bindet_die_Technik_mit_der_Instanz_als_Karte()
    {
        var gut = Aus(Linie());
        new ServiceCollection().BindeTechnik(GraphInstanzen.Keine, gut)
            .Should().Contain(d => d.ServiceType == typeof(TechnikWahl), "die Werte der Funktion binden wie die eines Knotens");
        var falsch = Linie();
        falsch.Werte["Pfadd"] = "/x";
        FluentActions.Invoking(() => new ServiceCollection().BindeTechnik(GraphInstanzen.Keine, Aus(falsch)))
            .Should().Throw<BootFehler>().WithMessage("*eingang:linie1/Dateiwaechter: unbekannte Felder Pfadd*")
            .Which.Karte.Should().Be("funktionsinstanz:linie1");
    }
}
