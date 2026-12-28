using System.Collections.Immutable;
using System.Reflection;
using Abstractions;
using Domain.SourceGeneration;
using FluentAssertions;
using Infrastructure.Funktionen;
using Infrastructure.SourceGeneration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Infrastructure.Pruefstand.Funktionen;

/// <summary>
/// Graphen aus Funktionen mit Signatur (docs/04 §4.4b), vom Quelltext bis zum Lauf: Der Generator schreibt den Plan, der Compiler prüft ihn, der Lauf rechnet ihn. Zwei Zusagen stehen hier als Tests:
/// Innen passt, was die richtigen Felder hat (Feld für Feld), und in die Domäne kommt ein Wert nur über eine Übersetzung.
/// </summary>
public class LaufTests
{
    private const string Vorspann = """
        using System; using System.Collections.Generic; using System.Linq; using System.Threading; using System.Threading.Tasks; using Abstractions;
        namespace Probe;
        public class Konto : IState { public int Version { get; set; } public Guid Id { get; set; } }
        public record Buche(Id<Konto> AggregateId, string Text, int Grenze) : ICommand<Konto>;
        public record Gebucht(int X) : IEvent;
        public record Pruefe(string Text, int Grenze) : ICommand;
        public record Anzahl(int Wert); public record Stimmung(string Wert); public record Urteil(string Text); public record Satz(string Text);
        public record ZuLang(int Um) : ITransientEvent;
        public class Zaehlen : IFunktion { public Anzahl Fuehre(string text) => new(text.Split(' ').Length); }
        public class Fuehlen : IFunktion { public async Task<Stimmung> Fuehre(string text) { await Task.Yield(); return new(text.Contains("gut") ? "froh" : "ernst"); } }
        public class Urteilen : IFunktion { public OneOf<Urteil, ZuLang> Fuehre(Anzahl anzahl, Stimmung stimmung, int grenze) => anzahl.Wert > grenze ? new ZuLang(anzahl.Wert - grenze) : new Urteil($"{anzahl.Wert} {stimmung.Wert}"); }
        public class Zerlegen : IFunktion { public IEnumerable<Satz> Fuehre(string text) => text.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(s => new Satz(s.Trim())); }

        """;

    private static readonly ImmutableArray<MetadataReference> Verweise = Referenzen();
    private static ImmutableArray<MetadataReference> Referenzen()
    {
        Type[] dazu = [typeof(Graphlauf), typeof(IGraph<>), typeof(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions), typeof(Microsoft.Extensions.Configuration.IConfigurationSection)];
        return [.. AppDomain.CurrentDomain.GetAssemblies().Concat(dazu.Select(t => t.Assembly)).Distinct().Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && !a.GetName().Name!.StartsWith("Domain") && !a.GetName().Name!.StartsWith("Bild"))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))];
    }

    private static CSharpCompilation Quelle(string code) => CSharpCompilation.Create("Probe.Laufzeit", [CSharpSyntaxTree.ParseText(Vorspann + code)], Verweise,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static async Task<string[]> Befunde(string code)
    {
        var c = Quelle(code);
        c.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty("die Probe selbst muss kompilieren");
        return [.. (await c.WithAnalyzers([new GraphAnalyzer()]).GetAnalyzerDiagnosticsAsync()).Select(d => d.Id + " " + d.GetMessage())];
    }

    private static (IReadOnlyList<GraphPlan> Graphen, IReadOnlyList<UebersetzungPlan> Uebersetzungen) Baue(string code)
    {
        CSharpGeneratorDriver.Create(new GraphGenerator()).RunGeneratorsAndUpdateCompilation(Quelle(code), out var neu, out _);
        neu.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty("das Erzeugte muss kompilieren, auch jedes Umfüllen");
        using var m = new MemoryStream();
        neu.Emit(m).Success.Should().BeTrue();
        var a = Assembly.Load(m.ToArray());
        T Alle<T>(string typ) => (T)a.GetType("Infrastructure.Funktionen." + typ)!.GetField("Alle")!.GetValue(null)!;
        return (Alle<IReadOnlyList<GraphPlan>>("GeneratedGraphen"), Alle<IReadOnlyList<UebersetzungPlan>>("GeneratedUebersetzungen"));
    }

    private sealed record Ergebnis(List<Laufausgabe> Ausgaben, List<string> Gerechnet)
    {
        public IEnumerable<string> Von(string pfad) => Ausgaben.Where(a => a.Pfad == pfad).Select(a => a.Wert.Wert.ToString()!);
    }

    private static readonly Guid Lauf = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static async Task<Ergebnis> Laufe(GraphPlan g, params object[] kopf)
    {
        var e = new Ergebnis([], []);
        await new Graphlauf(async (pfad, k, werte, kennung, nr) =>
        {
            e.Gerechnet.Add(pfad);
            var aus = new List<Laufwert>();
            await foreach (var x in k.Rechne!(k.Baue!(null!), werte, new Herkunft(Lauf, 1, default, null, "t"), default)) aus.Add(new(x, []));
            return aus;
        }, a => { e.Ausgaben.Add(a); return Task.CompletedTask; }, (_, _) => null).LaufeAsync(g.Lauf!, new Laufwert(Activator.CreateInstance(g.Lauf!.Kopf, kopf)!, []), Lauf, default);
        return e;
    }

    // ── Der Lauf ──

    [Fact]
    public async Task Zwei_Zweige_laufen_zusammen_und_der_Kopf_steht_jedem_Knoten_offen()
    {
        var g = Baue("public record P([Kopf] Zaehlen A, [Kopf] Fuehlen B, [Von(nameof(A), nameof(B))] [Ausgang<Urteil>] Urteilen C) : IGraph<Pruefe>;").Graphen.Single(x => x.Name == "P");
        (await Laufe(g, "alles gut", 5)).Von("C").Should().Equal("Urteil { Text = 2 froh }");
        (await Laufe(g, "eins zwei drei", 1)).Von("C").Should().Equal("ZuLang { Um = 2 }");
    }

    [Fact]
    public async Task Aus_einem_Strom_rechnet_der_naechste_je_Element_einmal_und_dieselbe_Rechnung_ergibt_dieselben_Kennungen()
    {
        var g = Baue("public record P([Kopf] Zerlegen A, [Von(nameof(A))] [Nimmt(\"text\", Aus = nameof(A))] Zaehlen B) : IGraph<Pruefe>;").Graphen.Single(x => x.Name == "P");
        var (eins, zwei) = (await Laufe(g, "a b. c. d e f", 1), await Laufe(g, "a b. c. d e f", 1));
        eins.Von("B").Should().Equal("Anzahl { Wert = 2 }", "Anzahl { Wert = 1 }", "Anzahl { Wert = 3 }");
        eins.Ausgaben.Select(a => a.Kennung).Should().OnlyHaveUniqueItems().And.Equal(zwei.Ausgaben.Select(a => a.Kennung));
    }

    [Fact]
    public async Task Ein_Graph_steht_als_Knoten_in_einem_anderen()
    {
        var g = Baue("""
            public record Innen([Kopf] Zaehlen A, [Kopf] Fuehlen B, [Von(nameof(A), nameof(B))] [Ausgang<Urteil>] Urteilen C) : IGraph<Pruefe>;
            public record Brief(string Betreff, string Text, int Grenze) : ICommand;
            public record Abgelegt(string Was);
            public class Ablegen : IFunktion { public Abgelegt Fuehre(string betreff, Urteil urteil) => new(betreff + ": " + urteil.Text); }
            public record Aussen([Kopf] Innen Pruefen, [Von(nameof(Pruefen))] Ablegen Ablage) : IGraph<Brief>;
            """).Graphen.Single(x => x.Name == "Aussen");
        var e = await Laufe(g, "Hallo", "sehr gut", 5);
        e.Von("Ablage").Should().Equal("Abgelegt { Was = Hallo: 2 froh }");
        e.Gerechnet.Should().Equal("Pruefen.A", "Pruefen.B", "Pruefen.C", "Ablage");
        g.Knoten.Select(k => k.Name).Should().Equal(GraphPlan.LaufSchritt, "Pruefen.A", "Pruefen.B", "Pruefen.C", "Ablage");
    }

    // ── Innen: was die richtigen Felder hat, passt ──

    private const string Bilder = """
        public record Lies(string Pfad) : ICommand;
        public record Mass(int Breite, int Hoehe); public record Groesse(long Breite, long Hoehe);
        public record Eingelesen(string Pfad, long Bytes, int Breite, IReadOnlyList<Mass> Kacheln, Mass Ganz);
        public class Einlesen : IFunktion { public Eingelesen Fuehre(string pfad) => new(pfad, 7, 640, new[] { new Mass(1, 2), new Mass(3, 4) }, new Mass(640, 480)); }
        public record Datei(string Pfad, long Bytes, string Art = "Bild"); public record Zerlegt(IReadOnlyList<Groesse> Kacheln, Groesse Ganz); public record Text(string Was);

        """;

    [Fact]
    public async Task Feld_fuer_Feld_auch_verschachtelt_und_je_Element_ohne_Uebersetzung_dazwischen()
    {
        var g = Baue(Bilder + """
            public class Beschreiben : IFunktion { public Text Fuehre(Datei datei, Zerlegt zerlegt, int breite) => new($"{datei} {breite} {string.Join("|", zerlegt.Kacheln)} {zerlegt.Ganz}"); }
            public record P([Kopf] Einlesen A, [Von(nameof(A))] Beschreiben B) : IGraph<Lies>;
            """).Graphen.Single(x => x.Name == "P");
        (await Laufe(g, "/x")).Von("B").Should().Equal("Text { Was = Datei { Pfad = /x, Bytes = 7, Art = Bild } 640 Groesse { Breite = 1, Hoehe = 2 }|Groesse { Breite = 3, Hoehe = 4 } Groesse { Breite = 640, Hoehe = 480 } }");
    }

    [Fact]
    public async Task Ausdruecklich_geht_vor()
    {
        var g = Baue("""
            public class Mehr : IFunktion { public Anzahl Fuehre(Anzahl anzahl) => new(anzahl.Wert * 10); }
            public class Vergleichen : IFunktion { public Urteil Fuehre(Anzahl links, Anzahl rechts, int um, string wozu) => new($"{links.Wert}:{rechts.Wert}:{um}:{wozu}"); }
            public record P([Kopf] Zaehlen A, [Von(nameof(A))] Mehr B, [Von(nameof(A), nameof(B))] [Nimmt("links", Aus = nameof(B))] [Nimmt("rechts", Aus = nameof(A))] [Nimmt("um", Aus = nameof(B), Feld = nameof(Anzahl.Wert))]
                [Nimmt("wozu", Kopf = nameof(Pruefe.Text))] Vergleichen C) : IGraph<Pruefe>;
            """).Graphen.Single(x => x.Name == "P");
        (await Laufe(g, "a b", 1)).Von("C").Should().Equal("Urteil { Text = 20:2:20:a b }");
    }

    [Theory]
    // Ein Feld fehlt · ein Feld hat einen anderen Typ · mehreres passt · eine Id ist nur sie selbst · hinter „viele“ wird nicht zusammengeführt · ein Tippfehler im Namen
    [InlineData("woher kommt der Wert", "public record Datei2(string Pfad, string Besitzer); public class F : IFunktion { public Text Fuehre(Datei2 datei) => new(\"\"); } public record P([Kopf] Einlesen A, [Von(nameof(A))] F B) : IGraph<Lies>;")]
    [InlineData("woher kommt der Wert", "public record Datei2(int Pfad); public class F : IFunktion { public Text Fuehre(Datei2 datei) => new(\"\"); } public record P([Kopf] Einlesen A, [Von(nameof(A))] F B) : IGraph<Lies>;")]
    [InlineData("mehreres passt", "public class F : IFunktion { public Text Fuehre(string pfad) => new(\"\"); } public record P([Kopf] Einlesen A, [Von(nameof(A))] F B) : IGraph<Lies>;")]
    [InlineData("woher kommt der Wert", "public record MitGuid(Guid Konto); public class G : IFunktion { public MitGuid Fuehre(string pfad) => new(default(Guid)); } public class F : IFunktion { public Text Fuehre(Id<Konto> konto) => new(\"\"); } public record P([Kopf] G A, [Von(nameof(A))] F B) : IGraph<Lies>;")]
    [InlineData("führt hinter A zusammen", "public class F : IFunktion { public Text Fuehre(Satz satz, Anzahl anzahl) => new(\"\"); } public record P([Kopf] Zerlegen A, [Kopf] Zaehlen B, [Von(nameof(A), nameof(B))] F C) : IGraph<Pruefe>;")]
    [InlineData("so heißt kein Parameter", "public record P([Kopf] [Nimmt(\"txt\", Kopf = nameof(Pruefe.Text))] Zaehlen A) : IGraph<Pruefe>;")]
    [InlineData("Kreis über", "public class F : IFunktion { public Anzahl Fuehre(Anzahl anzahl) => anzahl; } public record P([Von(\"B\")] F A, [Von(\"A\")] F B) : IGraph<Pruefe>;")]
    public async Task Was_nicht_eindeutig_passt_bricht_den_Build_statt_zu_raten(string text, string code) =>
        (await Befunde(Bilder + code)).Should().Contain(b => b.StartsWith("CQRS133") && b.Contains(text));

    // ── Hinaus: nur über eine Übersetzung ──

    [Theory]
    [InlineData("public class F : IFunktion { public Buche Fuehre(string text) => new(default, text, 1); }")]
    [InlineData("public class F : IFunktion { public Gebucht Fuehre(string text) => new(1); }")]
    [InlineData("public class F : IFunktion { public Task<OneOf<Urteil, Buche>> Fuehre(string text) => null!; }")]
    [InlineData("public class F : IFunktion { public IEnumerable<Pruefe> Fuehre(string text) => null!; }")]
    [InlineData("public class F : IFunktion { public Urteil Fuehre(Gebucht e) => new(\"\"); }")]
    [InlineData("public class F : IFunktion { public Urteil Fuehre(Buche c) => new(\"\"); }")]
    public async Task Eine_Funktion_kennt_keine_Nachricht_der_Domaene(string code) => (await Befunde(code)).Should().Contain(b => b.StartsWith("CQRS132"));

    private const string Graph = "public record P([Kopf] Zaehlen A, [Kopf] Fuehlen B, [Von(nameof(A), nameof(B))] [Ausgang<Urteil>] Urteilen C) : IGraph<Pruefe>;\n";

    [Fact]
    public void Eine_Uebersetzung_macht_aus_dem_Wert_ihres_Knotens_den_Command_der_Domaene()
    {
        var (graphen, alle) = Baue(Graph + """
            public class Urteil_Buche_1([Von<P>(nameof(P.C))] Urteil source, Pruefe kopf, Herkunft h) : ITranslate<Urteil, Buche> { public Buche Translate() => new(h.NeueId<Konto>(), source.Text, kopf.Grenze); }
            public class ZuLang_Buche_1([Von<P>(nameof(P.C))] ZuLang source) : ITranslate<ZuLang, Buche> { public Buche Translate() => new(default, "zu lang", source.Um); }
            """);
        var typ = graphen.Single(g => g.Name == "P").Lauf!.Kopf.Assembly;
        var urteil = Activator.CreateInstance(typ.GetType("Probe.Urteil")!, "fein")!;
        var u = new Uebersetzungen(alle);
        var plan = u.AmKnoten("P", "C", urteil.GetType()).Should().ContainSingle().Subject;
        var h = new Herkunft(Lauf, 1, default, null, "x");
        plan.AmKnoten!(urteil, Activator.CreateInstance(typ.GetType("Probe.Pruefe")!, "t", 9)!, h).ToString().Should().Contain("Text = fein, Grenze = 9");
        u.AmKnoten("P", "A", urteil.GetType()).Should().BeEmpty("sie gilt nur an ihrem Knoten");
        u.Fuer(urteil.GetType()).Should().BeEmpty("und nie nach dem Typ allein");
    }

    [Theory]
    [InlineData("gibt kein Stimmung aus", "public class U([Von<P>(nameof(P.C))] Stimmung source) : ITranslate<Stimmung, Buche> { public Buche Translate() => new(default, \"\", 1); }")]
    [InlineData("hat keinen Knoten", "public class U([Von<P>(\"D\")] Urteil source) : ITranslate<Urteil, Buche> { public Buche Translate() => new(default, \"\", 1); }")]
    [InlineData("wird ein Command der Domäne", "public class U([Von<P>(nameof(P.C))] Urteil source) : ITranslate<Urteil, Satz> { public Satz Translate() => new(\"\"); }")]
    // Ein Wert ohne Knoten: woher er kommt, muss dastehen.
    [InlineData("nimmt einen Command ohne Ziel", "public class U(Urteil source) : ITranslate<Urteil, Buche> { public Buche Translate() => new(default, \"\", 1); }")]
    public async Task Eine_Uebersetzung_nennt_genau_woher_ihr_Wert_kommt(string text, string code) => (await Befunde(Graph + code)).Should().Contain(b => (b.StartsWith("CQRS119") || b.StartsWith("CQRS121")) && b.Contains(text));
}
