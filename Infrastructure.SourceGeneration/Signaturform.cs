// In Projekt: Infrastructure.SourceGeneration (per Link auch in Domain.SourceGeneration und GraphExtractor.Kern)
// Dateiname: Signaturform.cs

using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;

namespace Infrastructure.SourceGeneration
{
    /// <summary>
    /// Die Lesart einer Funktion mit SIGNATUR (docs/04 §4.4b): eine Klasse <c>: IFunktion</c> mit genau einem <c>Fuehre</c>, einer gewöhnlichen Methode. Sie nimmt benannte Werte
    /// (dazu wahlweise <c>Herkunft</c> und <c>CancellationToken</c>) und gibt einen Wert, einen von mehreren (<c>OneOf</c>, je auch als <c>Task</c>) oder keine bis viele (<c>IEnumerable</c>,
    /// <c>IAsyncEnumerable</c>). Werte und Hinweise, nie ein Command oder Event: Was hinausgeht, entscheidet eine Übersetzung.
    /// </summary>
    internal static class Signaturform
    {
        public const string Regel = "CQRS132", Methode = "Fuehre";
        private const string A = "Abstractions.";

        internal sealed class Form
        {
            public INamedTypeSymbol Typ = null!;
            public List<IParameterSymbol> Nimmt = new List<IParameterSymbol>();
            /// <summary>Alle Parameter in Reihenfolge: <c>w</c> (ein Wert), <c>h</c> (Herkunft), <c>ct</c> (Abbruch).</summary>
            public List<(string Art, IParameterSymbol P)> Parameter = new List<(string, IParameterSymbol)>();
            public List<ITypeSymbol> Gibt = new List<ITypeSymbol>();
            public bool Task, Strom, StromAsync, Wahl;
            public List<(string Text, Location Ort)> Fehler = new List<(string, Location)>();
        }

        public static bool IstSignatur(INamedTypeSymbol t) =>
            t.TypeKind == TypeKind.Class && !t.IsAbstract && Funktionsform.Hat(t, Funktionsform.IFunktion) && t.GetMembers(Methode).OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Ordinary);

        public static bool IstHinweis(ITypeSymbol t) => Funktionsform.Hat(t, A + "ITransientEvent");

        public static Form Lies(INamedTypeSymbol t)
        {
            var f = new Form { Typ = t };
            var ort = t.Locations.FirstOrDefault() ?? Location.None;
            void Fehler(string text, ISymbol? s = null) => f.Fehler.Add((text, s?.Locations.FirstOrDefault() ?? ort));
            var alle = t.GetMembers(Methode).OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary).ToList();
            var m = alle[0];
            if (alle.Count > 1) Fehler("eine Funktion hat genau ein Fuehre", alle[1]);
            if (Funktionsform.HatAuf(t)) Fehler("eine Funktion hat eine Signatur (Fuehre) oder nimmt Nachrichten (Auf), nicht beides", m);
            if (m.IsStatic || m.DeclaredAccessibility != Accessibility.Public || m.IsGenericMethod || t.IsGenericType) Fehler("Fuehre ist eine öffentliche Methode der Klasse, nicht statisch und nicht generisch", m);
            if (Funktionsform.ZustandsParameter(t).FirstOrDefault() is { } z) Fehler("eine Funktion mit Signatur hat keinen gesicherten Zustand (IZustand<T>): was über einen Lauf hinaus gilt, gehört in ein Aggregat", z);
            foreach (var p in m.Parameters)
            {
                var n = Funktionsform.Name(p.Type);
                if (n == A + "Herkunft") f.Parameter.Add(("h", p));
                else if (n == "System.Threading.CancellationToken") f.Parameter.Add(("ct", p));
                else
                {
                    if (Funktionsform.Hat(p.Type, A + "IAggregatCommand") || Funktionsform.Hat(p.Type, A + "IEvent") && !IstHinweis(p.Type)) Fehler($"sie nimmt {p.Type.Name}, eine Nachricht der Domäne — eine Übersetzung macht daraus vorher einen Wert", p);
                    f.Parameter.Add(("w", p));
                    f.Nimmt.Add(p);
                }
            }
            var r = m.ReturnType;
            if (r is INamedTypeSymbol { Arity: 1 } h && Funktionsform.Name(h) == "System.Threading.Tasks.Task`1") { f.Task = true; r = h.TypeArguments[0]; }
            if (r is INamedTypeSymbol { Arity: 1 } s && Funktionsform.Name(s) is "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.IAsyncEnumerable`1")
            {
                f.Strom = true;
                f.StromAsync = Funktionsform.Name(r).Contains("IAsync");
                if (f.Task) Fehler("ein Strom steht nicht in einem Task — asynchron ist er ein IAsyncEnumerable<…>", m);
                r = ((INamedTypeSymbol)r).TypeArguments[0];
            }
            if (r is INamedTypeSymbol { IsGenericType: true } o && o.Name == "OneOf" && o.ContainingNamespace?.ToDisplayString() == "Abstractions") { f.Wahl = true; f.Gibt.AddRange(o.TypeArguments); }
            else f.Gibt.Add(r);
            if (m.ReturnsVoid || Funktionsform.Name(r) == "System.Threading.Tasks.Task") { Fehler("Fuehre gibt etwas zurück", m); f.Gibt.Clear(); }
            foreach (var g in f.Gibt)
                if (Funktionsform.Hat(g, A + "ICommand") || Funktionsform.Hat(g, A + "IEvent") && !IstHinweis(g))
                    Fehler($"sie gibt {g.Name}, einen {(Funktionsform.Hat(g, A + "ICommand") ? "Command" : "Event")} — eine Funktion gibt Werte und Hinweise; was in der Domäne geschieht, macht eine Übersetzung an ihrem Knoten daraus", m);
            foreach (var g in f.Gibt.GroupBy(Funktionsform.Voll).Where(g => g.Count() > 1)) Fehler($"zwei Ausgaben sind {g.First().Name} — wer sie nimmt, könnte sie nicht unterscheiden", m);
            return f;
        }
    }
}
