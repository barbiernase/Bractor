// In Projekt: Infrastructure.SourceGeneration (per Link auch in Domain.SourceGeneration)
// Dateiname: Vorgangsform.cs

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

namespace Infrastructure.SourceGeneration
{
    /// <summary>
    /// Die EINE Lesart eines VORGANGS (docs/04 §4.4a), nur aus Signaturen: <c>partial class X[(X.Werte werte)] : IVorgang</c> mit genau einem <c>Start(Event)</c> und beliebig vielen
    /// <c>Auf(Event, …)</c>. Was eine Methode gibt: ein <c>Schritt&lt;Hin, Zurueck&gt;</c>, ein Command an ein Aggregat, <c>Fertig</c>, <c>Abbruch</c>, <c>KeinZurueck</c>, mehreres als Tupel,
    /// je Element als <c>IEnumerable</c>.
    /// </summary>
    internal static class Vorgangsform
    {
        /// <summary>Die Regeln (Kennungen): Form · womit er beginnt · das Zurück geht dorthin, wohin es hinausging · er merkt sich nichts · er hört auf ein Event, das niemand ausgibt.</summary>
        public const string Form_ = "CQRS127", Beginn = "CQRS128", Rueckweg = "CQRS129", Merkt = "CQRS130", NieAusgegeben = "CQRS131";

        internal sealed class Zeile
        {
            public IMethodSymbol Methode = null!;
            public bool IstStart;
            public List<INamedTypeSymbol> Wenn = new List<INamedTypeSymbol>();
        }

        internal sealed class Form
        {
            public INamedTypeSymbol Typ = null!;
            public INamedTypeSymbol? Start;
            public List<Zeile> Zeilen = new List<Zeile>();
            /// <summary>Der Record <c>Werte</c> des Konstruktors; null, wenn er keine nimmt.</summary>
            public INamedTypeSymbol? Werte;
            public List<(string Id, string Text, Location Ort)> Fehler = new List<(string, string, Location)>();
        }

        private const string A = "Abstractions.";
        public static bool IstVorgang(INamedTypeSymbol t) => t.TypeKind == TypeKind.Class && !t.IsAbstract && t.AllInterfaces.Any(i => i.ToDisplayString() == A + "IVorgang");
        public static bool IstHinweis(ITypeSymbol t) => Funktionsform.Hat(t, A + "ITransientEvent");

        public static Form Lies(INamedTypeSymbol t)
        {
            var f = new Form { Typ = t };
            var ort = t.Locations.FirstOrDefault() ?? Location.None;
            void Fehler(string id, string text, ISymbol? s = null) => f.Fehler.Add((id, $"'{t.Name}': {text}", s?.Locations.FirstOrDefault() ?? ort));

            if (t.DeclaringSyntaxReferences.Length > 0 && !t.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax c && c.Modifiers.Any(m => m.ValueText == "partial")))
                Fehler(Form_, "ein Vorgang ist partial, der Generator schreibt ihm Neu<T>(), IdAus<T, TEvent>() und seinen Plan");
            var ctor = t.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public).OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
            if (ctor is { Parameters.Length: > 0 })
            {
                f.Werte = ctor.Parameters[0].Type as INamedTypeSymbol;
                if (ctor.Parameters.Length > 1 || f.Werte is not { IsRecord: true, Name: "Werte" } || !SymbolEqualityComparer.Default.Equals(f.Werte.ContainingType, t))
                    Fehler(Form_, $"sein Konstruktor nimmt höchstens {t.Name}.Werte (was die Umgebung festlegt)", ctor);
            }
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary && m.DeclaredAccessibility == Accessibility.Public && !m.IsStatic))
            {
                if (m.Name is not ("Start" or "Auf")) { Fehler(Form_, $"{m.Name} — ein Vorgang hat nur Start und Auf", m); continue; }
                var z = new Zeile { Methode = m, IstStart = m.Name == "Start", Wenn = m.Parameters.Select(p => p.Type).OfType<INamedTypeSymbol>().ToList() };
                if (m.Parameters.Length == 0 || z.Wenn.Count != m.Parameters.Length || z.Wenn.Any(e => !Funktionsform.Hat(e, A + "IEvent"))) { Fehler(Form_, $"{m.Name} nimmt Events", m); continue; }
                foreach (var g in Gibt(m.ReturnType)) PruefeAusgabe(g, m);
                f.Zeilen.Add(z);
            }
            var starts = f.Zeilen.Where(z => z.IstStart).ToList();
            if (starts.Count != 1 || starts[0].Wenn.Count != 1) Fehler(Beginn, $"ein Vorgang hat genau ein Start mit genau einem Event{(starts.Count > 1 ? $", nicht {starts.Count}" : "")}", starts.LastOrDefault()?.Methode);
            else if (IstHinweis(f.Start = starts[0].Wenn[0])) Fehler(Beginn, $"beginnt mit {f.Start.Name}, einem Hinweis: der steht nicht im Log und kann nichts beginnen", starts[0].Methode);
            foreach (var s in t.GetMembers().Where(m => !m.IsImplicitlyDeclared && !m.IsStatic && m is IFieldSymbol or IPropertySymbol { SetMethod: not null }))
                Fehler(Merkt, $"{s.Name} — ein Vorgang merkt sich nichts; muss etwas gezählt oder gewählt werden, entscheidet es ein Aggregat", s);
            return f;

            void PruefeAusgabe(ITypeSymbol g, IMethodSymbol m)
            {
                if (g is INamedTypeSymbol { Name: "Schritt", Arity: 2 } s && s.ContainingNamespace.ToDisplayString() == "Abstractions")
                {
                    if (Ziel(s.TypeArguments[0]) is { } hin && Ziel(s.TypeArguments[1]) is { } her && !SymbolEqualityComparer.Default.Equals(hin, her))
                        Fehler(Rueckweg, $"das Zurück {s.TypeArguments[1].Name} geht an {her.Name}, hinaus ging es mit {s.TypeArguments[0].Name} an {hin.Name}", m);
                }
                else if (Ziel(g) is null && g.ToDisplayString() is not (A + "Fertig" or A + "Abbruch" or A + "KeinZurueck"))
                    Fehler(Form_, $"{m.Name} gibt {g.Name} — hinaus gehen Commands an Aggregate, Schritt<Hin, Zurueck>, Fertig, Abbruch oder KeinZurueck", m);
            }
        }

        /// <summary>Das Aggregat eines Commands (<c>ICommand&lt;T&gt;</c>).</summary>
        public static ITypeSymbol? Ziel(ITypeSymbol c) => c.AllInterfaces.FirstOrDefault(i => i.IsGenericType && i.OriginalDefinition.ToDisplayString() == A + "ICommand<TAggregat>")?.TypeArguments[0];

        /// <summary>Was eine Rückgabe enthält: Tupel und Aufzählung aufgelöst.</summary>
        public static IEnumerable<ITypeSymbol> Gibt(ITypeSymbol t) =>
            t is INamedTypeSymbol { IsTupleType: true } p ? p.TupleElements.SelectMany(e => Gibt(e.Type))
            : t is INamedTypeSymbol { Name: "IEnumerable", Arity: 1 } l ? Gibt(l.TypeArguments[0]) : new[] { t };
    }
}
