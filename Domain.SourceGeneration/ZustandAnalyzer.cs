using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Infrastructure.SourceGeneration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Domain.SourceGeneration;

/// <summary>
/// <b>CQRS105 (R19)</b> — Zustand einer Funktion nur über <c>IZustand&lt;T&gt;</c> im Konstruktor einer Funktions-Klasse
/// (docs/04 §4.4, docs/10 E6). Eine Funktion ist ein Actor, dessen Aktivierung umziehen, passivieren und neu starten kann: Zustand in einem Feld oder einer Eigenschaft
/// ginge dabei still verloren (und eine gleichbleibende Funktion rechnete beim Wiederholen anders — derselbe Eingang, ein anderer Zähler). Geprüft
/// wird an jeder Funktions-Klasse (Baustein und Umsetzung einer Funktion draußen):
/// <list type="bullet">
/// <item>kein veränderliches Feld (Instanz oder statisch, nicht <c>readonly</c>/<c>const</c>), keine Eigenschaft mit <c>set</c>;</item>
/// <item>kein <c>readonly</c>-Feld einer veränderlichen Sammlung (Liste, Wörterbuch, Menge, Array, <c>StringBuilder</c>) — das wäre Zustand durch die
///   Hintertür;</item>
/// <item><c>IZustand&lt;T&gt;</c> steht nur im Konstruktor einer Funktions-Klasse oder einer Technik-Umsetzung (im Konstruktor einer Funktion — ihr
///   Zustand gehört der Aktivierung ihres Halters und wird mit dessen Position gesichert); nicht in der Umsetzung einer
///   Schnittstelle mit Eingängen (draußen lebt der Zustand im Worker, A8), nicht in einem Aggregat oder sonst wo. Je Klasse höchstens einer, T eine
///   eigene, nicht generische Klasse.</item>
/// </list>
/// Eine QUELLART ist davon ausgenommen (docs/10 E18): sie läuft im Rechnerdienst, das Framework sichert für sie nichts, und
/// was sie schon gesehen hat, merkt sie sich selbst — in einem Feld, einer eigenen Datei. Meldet sie ein Element erneut, trägt es dieselbe Kennung aus dem
/// Inhalt; <c>IZustand&lt;T&gt;</c> nimmt sie nicht (CQRS100). Technik im Konstruktor (gehalten in <c>readonly</c>-Feldern oder Parametern) ist
/// Ressource der Aktivierung, kein Zustand. Nur Code-Fakten:
/// Marker, Konstruktor-Parameter, Feld- und Eigenschafts-Symbole.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ZustandAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "CQRS105";

    private static readonly DiagnosticDescriptor Regel = new(Id, "Zustand einer Funktion nur über IZustand<T>",
        "'{0}': {1} — Zustand einer Funktion nur über IZustand<T> im Konstruktor einer Funktions-Klasse; er wird mit der Position gesichert und kommt "
        + "beim Umzug mit, alles andere ginge still verloren (R19)",
        "CQRS.Funktion", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Regel);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var technik = Funktionsform.Techniken(Vertragsassemblies.Typen(start.Compilation));
            start.RegisterSymbolAction(ctx => Pruefe(ctx, technik), SymbolKind.NamedType);
        });
    }

    private static readonly string[] Sammlungen =
    {
        "System.Collections.Generic.List`1", "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1", "System.Collections.Generic.Stack`1", "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedSet`1", "System.Collections.Generic.LinkedList`1", "System.Collections.Generic.SortedList`2",
        "System.Collections.Concurrent.ConcurrentDictionary`2", "System.Collections.Concurrent.ConcurrentQueue`1",
        "System.Collections.Concurrent.ConcurrentBag`1", "System.Collections.Concurrent.ConcurrentStack`1", "System.Text.StringBuilder",
        "System.Collections.ArrayList", "System.Collections.Hashtable",
    };

    private static bool Veraenderlich(ITypeSymbol t) =>
        t is IArrayTypeSymbol || (t is INamedTypeSymbol n && Sammlungen.Contains(Funktionsform.Name(n)));

    private static void Pruefe(SymbolAnalysisContext ctx, Funktionsform.Technikmenge technik)
    {
        var t = (INamedTypeSymbol)ctx.Symbol;
        if (t.TypeKind != TypeKind.Class) return;
        var ohneEingang = !t.IsAbstract && Funktionsform.IstOhneEingang(t);
        var baustein = !t.IsAbstract && Funktionsform.IstFunktion(t);
        var technikUmsetzung = !t.IsAbstract && technik.IstUmsetzung(t);

        // IZustand<T> außerhalb einer Funktions-Klasse bzw. Technik-Umsetzung.
        if (!baustein && !technikUmsetzung)
            foreach (var c in t.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared))
                foreach (var p in c.Parameters.Where(p => Funktionsform.IstZustand(p.Type)))
                    ctx.ReportDiagnostic(Diagnostic.Create(Regel, p.Locations.FirstOrDefault() ?? t.Locations.FirstOrDefault(), t.Name,
                        $"'{p.Type.ToDisplayString()}' steht im Konstruktor von etwas, das keine Funktion ist"));
        // Die Form des Zustands einer Technik-Umsetzung (bei einer Funktion prüft sie der Generator, CQRS100).
        if (technikUmsetzung)
        {
            var fehler = new List<(string Text, Location Ort)>();
            Funktionsform.ZustandVon(t, fehler);
            foreach (var (text, ort) in fehler) ctx.ReportDiagnostic(Diagnostic.Create(Regel, ort, t.Name, text));
        }

        if (!baustein || ohneEingang) return;   // eine Funktion ohne Eingang merkt sich selbst, was sie gesehen hat
        foreach (var m in t.GetMembers().Where(m => !m.IsImplicitlyDeclared))
        {
            switch (m)
            {
                case IFieldSymbol f when f.IsConst:
                    break;
                case IFieldSymbol f when !f.IsReadOnly:
                    ctx.ReportDiagnostic(Diagnostic.Create(Regel, f.Locations.FirstOrDefault(), t.Name,
                        $"das Feld '{f.Name}' ist veränderlich{(f.IsStatic ? " (statisch)" : "")}"));
                    break;
                case IFieldSymbol f when Veraenderlich(f.Type):
                    ctx.ReportDiagnostic(Diagnostic.Create(Regel, f.Locations.FirstOrDefault(), t.Name,
                        $"das Feld '{f.Name}' hält eine veränderliche Sammlung ({f.Type.ToDisplayString()})"));
                    break;
                case IPropertySymbol p when p.SetMethod is { IsInitOnly: false }:
                    ctx.ReportDiagnostic(Diagnostic.Create(Regel, p.Locations.FirstOrDefault(), t.Name, $"die Eigenschaft '{p.Name}' hat einen Setter"));
                    break;
            }
        }
    }
}
