using System.Collections.Immutable;
using Abstractions;
using Domain.SourceGeneration;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Infrastructure.Pruefstand.Vorgaenge;

/// <summary>CQRS127–CQRS130: die Form eines Vorgangs (docs/04 §4.4a), und dass das Erzeugte kompiliert.</summary>
public class VorgangGeneratorTests
{
    private const string Vorspann = """
        using System; using System.Collections.Generic; using Abstractions;
        namespace Probe.Vorgaenge;
        public class Platz : IState { public int Version { get; set; } public Guid Id { get; set; } }
        public class Zahlung : IState { public int Version { get; set; } public Guid Id { get; set; } }
        public record Halte(Id<Platz> AggregateId, int Nr = 0) : ICommand<Platz>;
        public record GibFrei(Id<Platz> AggregateId) : ICommand<Platz>;
        public record Storniere(Id<Zahlung> AggregateId) : ICommand<Zahlung>;
        public record Angefragt(Id<Platz> Platz) : IEvent;
        public record Gehalten : IEvent;
        public record Belegt : ITransientEvent;

        """;

    private static (string[] Befunde, string Code) Erzeuge(string code)
    {
        _ = typeof(IVorgang);
        var refs = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToImmutableArray();
        var comp = CSharpCompilation.Create("Probe.Vorgaenge", [CSharpSyntaxTree.ParseText(Vorspann + code)], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new VorgangGenerator()).RunGeneratorsAndUpdateCompilation(comp, out var neu, out var befunde);
        if (befunde.IsEmpty) neu.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty("das Erzeugte muss kompilieren");
        return (befunde.Select(b => b.Id).ToArray(), string.Join('\n', neu.SyntaxTrees.Skip(1)));
    }

    [Fact]
    public void Aus_der_Klasse_wird_ein_Plan_mit_Werten_Tupeln_und_Ablehnungen()
    {
        var (befunde, code) = Erzeuge("""
            public sealed partial class Buchung(Buchung.Werte werte) : IVorgang
            {
                public (KeinZurueck, Schritt<Halte, GibFrei>, IEnumerable<Halte>) Start(Angefragt a) => (new(), (new Halte(a.Platz, werte.Nr), new GibFrei(a.Platz)), [new Halte(Neu<Platz>())]);
                public Halte Auf(Gehalten g, Angefragt a) => new(IdAus<Platz, Gehalten>());
                public Abbruch Auf(Belegt b) => new();
                public sealed record Werte(int Nr, string? Text);
            }
            """);
        befunde.Should().BeEmpty();
        code.Should().Contain("Gib(r.Item1, r.Item2, r.Item3)").And.Contain("lies(\"Nr\", typeof(int))").And.Contain("typeof(string)");
    }

    [Theory]
    [InlineData("CQRS127", "public sealed class V : IVorgang { public Halte Start(Angefragt a) => new(a.Platz); }")]
    [InlineData("CQRS127", "public sealed partial class V : IVorgang { public Halte Start(Angefragt a) => new(a.Platz); public string Auf(Gehalten g) => \"\"; }")]
    [InlineData("CQRS127", "public sealed partial class V(int x) : IVorgang { public Halte Start(Angefragt a) => new(a.Platz, x); }")]
    [InlineData("CQRS127", "public sealed partial class V : IVorgang { public Halte Start(Angefragt a) => new(a.Platz); public void Mache() { } }")]
    [InlineData("CQRS128", "public sealed partial class V : IVorgang { public Fertig Auf(Gehalten g) => new(); }")]
    [InlineData("CQRS128", "public sealed partial class V : IVorgang { public Fertig Start(Belegt b) => new(); }")]
    [InlineData("CQRS129", "public sealed partial class V : IVorgang { public Schritt<Halte, Storniere> Start(Angefragt a) => (new Halte(a.Platz), new Storniere(Neu<Zahlung>())); }")]
    [InlineData("CQRS130", "public sealed partial class V : IVorgang { private int _n; public Halte Start(Angefragt a) => new(a.Platz, _n++); }")]
    public void Was_kein_Vorgang_ist_bricht_den_Build(string regel, string code) => Erzeuge(code).Befunde.Should().Contain(regel);
}
