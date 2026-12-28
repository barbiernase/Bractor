// In Projekt: Infrastructure.SourceGeneration (per Link auch in Domain.SourceGeneration und GraphExtractor.Kern)
// Dateiname: Laufform.cs

using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;

namespace Infrastructure.SourceGeneration
{
    /// <summary>
    /// Die Lesart eines Graphen aus Funktionen mit Signatur (docs/04 §4.4b): <c>record X([Kopf] F A, [Von(nameof(A))] G B) : IGraph&lt;TKopf&gt;</c>. Je Parameter eines Knotens steht am Ende genau
    /// eine Quelle mit dem Ausdruck, der seinen Wert bildet: ausdrücklich, nach dem Typ, Feld für Feld oder ein einzelnes Feld. Passt nichts oder mehreres, ist es ein Fehler, keine Vermutung.
    /// </summary>
    internal static class Laufform
    {
        public const string Regel = "CQRS133";
        private const string A = "Abstractions.";

        internal sealed class Zufluss
        {
            public IParameterSymbol Parameter = null!;
            /// <summary>Der Knoten, aus dem er kommt; null: aus dem Kopf oder der Umgebung.</summary>
            public string? Knoten;
            /// <summary>Der Typ der Ausgabe dieses Knotens.</summary>
            public ITypeSymbol? Von;
            /// <summary>Der Ausdruck über <c>x</c>: die Ausgabe bzw. der Kopf.</summary>
            public string Ausdruck = "";
            public bool Umgebung, Standard;
        }

        internal sealed class Knoten
        {
            public string Name = "";
            public INamedTypeSymbol Typ = null!;
            public Signaturform.Form? Funktion;
            public Form? Teil;
            public List<string> Von = new List<string>();
            public List<Zufluss> Nimmt = new List<Zufluss>();
            public IEnumerable<IParameterSymbol> Parameter => Funktion != null ? Funktion.Nimmt : Teil?.Kopf is { } k ? Felder(k) : Enumerable.Empty<IParameterSymbol>();
            public IEnumerable<ITypeSymbol> Gibt => Funktion != null ? Funktion.Gibt : Teil != null ? Teil.Ausgaenge.Select(a => a.Typ) : Enumerable.Empty<ITypeSymbol>();
        }

        internal sealed class Form
        {
            public INamedTypeSymbol Typ = null!;
            public INamedTypeSymbol? Kopf;
            public List<Knoten> Knoten = new List<Knoten>();
            public List<(string Knoten, ITypeSymbol Typ)> Ausgaenge = new List<(string, ITypeSymbol)>();
            public List<(string Text, Location Ort)> Fehler = new List<(string, Location)>();
            /// <summary>Kommt an einem Ausgang je Lauf keine bis viele an?</summary>
            public bool Viele(string knoten, HashSet<string>? gesehen = null)
            {
                gesehen ??= new HashSet<string>();
                if (!gesehen.Add(knoten) || Knoten.FirstOrDefault(k => k.Name == knoten) is not { } k) return false;
                return k.Funktion?.Strom == true || k.Teil is { } t && t.Ausgaenge.Any(a => t.Viele(a.Knoten)) || k.Nimmt.Any(z => z.Knoten is { } v && Viele(v, gesehen));
            }
        }

        public static bool IstLauf(INamedTypeSymbol t) => t.TypeKind == TypeKind.Class && !t.IsAbstract && Kopf(t) != null;
        public static INamedTypeSymbol? Kopf(INamedTypeSymbol t) => t.AllInterfaces.FirstOrDefault(i => i.Arity == 1 && Funktionsform.Name(i) == A + "IGraph`1")?.TypeArguments[0] as INamedTypeSymbol;

        private static IMethodSymbol? Bau(INamedTypeSymbol t) => t.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public && !(c.Parameters.Length == 1 && Gleich(c.Parameters[0].Type, t)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        private static IEnumerable<IParameterSymbol> Felder(INamedTypeSymbol t) => Bau(t)?.Parameters ?? Enumerable.Empty<IParameterSymbol>();
        private static bool Gleich(ITypeSymbol a, ITypeSymbol b) => Funktionsform.Voll(a.WithNullableAnnotation(NullableAnnotation.None)) == Funktionsform.Voll(b.WithNullableAnnotation(NullableAnnotation.None));
        private static bool Heisst(string a, string b) => string.Equals(a, b, System.StringComparison.OrdinalIgnoreCase);

        // ── Was passt ──

        /// <summary>Ein Datentyp: ein Record mit Feldern, kein Hinweis und keine Nachricht (als Quelle darf es der Kopf sein). Eine Id ist keiner: sie passt nur auf sich selbst.</summary>
        private static bool IstDatentyp(ITypeSymbol t, bool alsQuelle) => t is INamedTypeSymbol { IsRecord: true, IsAbstract: false } n && Funktionsform.Name(n) != A + "Id`1" && Felder(n).Any()
            && !Funktionsform.Hat(n, A + "IEvent") && (alsQuelle || !Funktionsform.Hat(n, A + "ICommand"));

        public static IEnumerable<IPropertySymbol> Eigenschaften(ITypeSymbol t)
        {
            for (var b = (ITypeSymbol?)t; b != null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                foreach (var e in b.GetMembers().OfType<IPropertySymbol>())
                    if (e.DeclaredAccessibility == Accessibility.Public && !e.IsStatic && !e.IsIndexer && e.GetMethod != null && e.Name != "EqualityContract") yield return e;
        }

        /// <summary>Der Ausdruck, der <paramref name="x"/> vom Typ <paramref name="von"/> zu einem <paramref name="nach"/> macht: er selbst, oder Feld für Feld umgefüllt (auch je Element einer Liste); null, wenn
        /// es nicht passt. Hat die Quelle mehr Felder, fallen sie weg; fehlt eines ohne Standardwert, passt sie nicht.</summary>
        public static string? Passt(ITypeSymbol von, ITypeSymbol nach, string x, int tiefe = 0)
        {
            if (Gleich(von, nach)) return x;
            if (Uebersetzungsform.Ausdruck(von, nach, x, ausdruecklich: false) is { } selbst) return selbst;
            if (tiefe > 6) return null;
            if (Element(von) is { } a && Element(nach) is { } b && nach is INamedTypeSymbol { TypeKind: TypeKind.Interface })
                return Passt(a, b, "y" + tiefe, tiefe + 1) is { } je ? $"global::System.Linq.Enumerable.ToList(global::System.Linq.Enumerable.Select({x}, y{tiefe} => {je}))" : null;
            if (!IstDatentyp(von, true) || !IstDatentyp(nach, false)) return null;
            var teile = new List<string>();
            foreach (var f in Felder((INamedTypeSymbol)nach))
            {
                var q = Eigenschaften(von).FirstOrDefault(e => Heisst(e.Name, f.Name));
                if (q != null && Passt(q.Type, f.Type, x + "." + q.Name, tiefe + 1) is { } wert) teile.Add(f.Name + ": " + wert);
                else if (!f.HasExplicitDefaultValue) return null;
            }
            return teile.Count == 0 ? null : $"new {Funktionsform.Voll(nach.WithNullableAnnotation(NullableAnnotation.None))}({string.Join(", ", teile)})";
        }

        private static ITypeSymbol? Element(ITypeSymbol t) => t is INamedTypeSymbol { Arity: 1 } n && Funktionsform.Name(n) is "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.IReadOnlyCollection`1"
            or "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.List`1" ? ((INamedTypeSymbol)t).TypeArguments[0] : t is IArrayTypeSymbol a ? a.ElementType : null;

        // ── Lesen ──

        public static Form Lies(INamedTypeSymbol t) => Lies(t, new HashSet<string>());

        private static Form Lies(INamedTypeSymbol t, HashSet<string> aussen)
        {
            var f = new Form { Typ = t, Kopf = Kopf(t) };
            var ort = t.Locations.FirstOrDefault() ?? Location.None;
            void Fehler(string text, ISymbol? s = null) => f.Fehler.Add((text, s?.Locations.FirstOrDefault() ?? ort));
            if (!aussen.Add(Funktionsform.Voll(t))) { Fehler("ein Graph steht nicht in sich selbst"); return f; }
            if (Funktionsform.Hat(f.Kopf!, A + "IAggregatCommand")) Fehler($"der Kopf {f.Kopf!.Name} geht an ein Aggregat — ein Graph beginnt mit einem Command seines Katalogs");
            var ps = Bau(t)?.Parameters ?? System.Collections.Immutable.ImmutableArray<IParameterSymbol>.Empty;
            foreach (var p in ps)
            {
                var k = new Knoten { Name = p.Name, Typ = (p.Type as INamedTypeSymbol)! };
                f.Knoten.Add(k);
                if (k.Typ != null && Signaturform.IstSignatur(k.Typ)) k.Funktion = Signaturform.Lies(k.Typ);
                else if (k.Typ != null && IstLauf(k.Typ))
                {
                    k.Teil = Lies(k.Typ, new HashSet<string>(aussen));
                    if (k.Teil.Fehler.Count > 0) Fehler($"{p.Name}: der Graph {k.Typ.Name} hat selbst Fehler ({k.Teil.Fehler[0].Text})", p);
                }
                else Fehler($"{p.Name}: {p.Type.ToDisplayString()} ist keine Funktion mit Signatur (Fuehre) und kein Graph mit Kopf (IGraph<TKopf>)", p);
                foreach (var a in p.GetAttributes().Where(a => a.AttributeClass?.Name == "VonAttribute" && a.AttributeClass.Arity == 0))
                    k.Von.AddRange(a.ConstructorArguments.SelectMany(c => c.Kind == TypedConstantKind.Array ? c.Values.Select(v => v.Value as string) : new[] { c.Value as string }).OfType<string>());
            }
            foreach (var p in ps) if (f.Knoten.First(k => k.Name == p.Name) is { Typ: not null } k && (k.Funktion ?? (object?)k.Teil) != null) Binde(f, k, p, Fehler);
            foreach (var p in ps)
                foreach (var a in p.GetAttributes().Where(a => a.AttributeClass is { Name: "AusgangAttribute", Arity: 1 }))
                {
                    var typ = a.AttributeClass!.TypeArguments[0];
                    if (f.Knoten.First(k => k.Name == p.Name).Gibt.Any(g => Gleich(g, typ))) f.Ausgaenge.Add((p.Name, typ)); else Fehler($"{p.Name}: [Ausgang<{typ.Name}>], das gibt er nicht aus", p);
                }
            foreach (var g in f.Ausgaenge.GroupBy(a => Funktionsform.Voll(a.Typ)).Where(g => g.Count() > 1)) Fehler($"zwei Ausgänge sind {g.First().Typ.Name} — wer den Graphen einsetzt, könnte sie nicht unterscheiden");
            if (Kreis(f) is { } im) Fehler("Kreis über " + im);
            foreach (var k in f.Knoten)
                if (k.Nimmt.Select(z => z.Knoten).OfType<string>().Distinct().ToList() is { Count: > 1 } her && her.FirstOrDefault(n => f.Viele(n)) is { } v)
                    Fehler($"{k.Name}: führt hinter {v} zusammen, das keine bis viele gibt — was gehört dann zu was?", ps.First(p => p.Name == k.Name));
            return f;
        }

        private static void Binde(Form f, Knoten k, IParameterSymbol p, System.Action<string, ISymbol?> Fehler)
        {
            foreach (var n in k.Von.Where(n => f.Knoten.All(q => q.Name != n))) Fehler($"{k.Name}: [Von] nennt {n}, das ist kein Knoten", p);
            var vor = k.Von.Select(n => f.Knoten.FirstOrDefault(q => q.Name == n)).OfType<Knoten>().ToList();
            var nimmt = p.GetAttributes().Where(a => a.AttributeClass?.Name == "NimmtAttribute").ToList();
            foreach (var a in nimmt.Where(a => k.Parameter.All(x => x.Name != a.ConstructorArguments[0].Value as string))) Fehler($"{k.Name}: [Nimmt] nennt {a.ConstructorArguments[0].Value}, so heißt kein Parameter von {k.Typ.Name}", p);
            foreach (var x in k.Parameter)
            {
                var a = nimmt.FirstOrDefault(a => a.ConstructorArguments[0].Value as string == x.Name);
                T? Wert<T>(string n) => a!.NamedArguments.FirstOrDefault(z => z.Key == n).Value.Value is T t ? t : default;
                var wo = $"{k.Name}.{x.Name}";
                if (a != null && Wert<bool>("Umgebung"))
                {
                    if (!Ctorbindung.FeldBindbar(x.Type)) Fehler($"{wo}: ein {x.Type.Name} lässt sich in der Umgebung nicht festlegen, nur einfache Werte", p);
                    k.Nimmt.Add(new Zufluss { Parameter = x, Umgebung = true });
                    continue;
                }
                var kandidaten = new List<(int Rang, Zufluss Z)>();
                void Aus(string? knoten, ITypeSymbol typ, string? nurFeld, bool ganz)
                {
                    void Dazu(int rang, string? ausdruck) { if (ausdruck != null) kandidaten.Add((rang, new Zufluss { Parameter = x, Knoten = knoten, Von = knoten is null ? null : typ, Ausdruck = ausdruck })); }
                    if (nurFeld != null) { foreach (var e in Eigenschaften(typ).Where(e => e.Name == nurFeld)) Dazu(0, Passt(e.Type, x.Type, "x." + e.Name)); return; }
                    if (ganz) Dazu(Gleich(typ, x.Type) ? 1 : 2, Passt(typ, x.Type, "x"));
                    foreach (var e in Eigenschaften(typ).Where(e => Heisst(e.Name, x.Name))) Dazu(3, Passt(e.Type, x.Type, "x." + e.Name));
                }
                if (a != null && Wert<string>("Kopf") is { } kf) Aus(null, f.Kopf!, kf == "*" ? null : kf, kf == "*");
                else if (a != null && Wert<string>("Aus") is { } aus)
                {
                    if (vor.FirstOrDefault(v => v.Name == aus) is not { } q) { Fehler($"{wo}: kommt laut [Nimmt] aus {aus}, das steht nicht in [Von]", p); continue; }
                    foreach (var g in q.Gibt) Aus(q.Name, g, Wert<string>("Feld"), true);
                }
                else
                {
                    foreach (var q in vor) foreach (var g in q.Gibt) Aus(q.Name, g, null, true);
                    Aus(null, f.Kopf!, null, true);
                }
                var beste = kandidaten.Count == 0 ? kandidaten : kandidaten.Where(c => c.Rang == kandidaten.Min(z => z.Rang)).ToList();
                if (beste.Count == 1) { k.Nimmt.Add(beste[0].Z); continue; }
                if (beste.Count == 0 && x.HasExplicitDefaultValue && a is null) { k.Nimmt.Add(new Zufluss { Parameter = x, Standard = true }); continue; }
                Fehler(beste.Count == 0 ? $"{wo}: woher kommt der Wert? {(a != null ? "Was [Nimmt] nennt," : "Weder die Knoten in [Von] noch der Kopf")} passt nicht auf {x.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}"
                    : $"{wo}: mehreres passt ({string.Join(", ", beste.Select(b => (b.Z.Knoten ?? "Kopf") + b.Z.Ausdruck.Substring(b.Z.Ausdruck.StartsWith("x") ? 1 : b.Z.Ausdruck.Length)).Distinct())}) — [Nimmt(\"{x.Name}\", Aus = …)] sagt, was gilt", p);
            }
            foreach (var v in vor.Where(v => k.Nimmt.Count == k.Parameter.Count() && k.Nimmt.All(z => z.Knoten != v.Name))) Fehler($"{k.Name}: [Von] nennt {v.Name}, nimmt aber nichts von ihm", p);
            if (k.Nimmt.All(z => z.Knoten is null) && !p.GetAttributes().Any(a => a.AttributeClass?.Name == "KopfAttribute") && k.Nimmt.Count == k.Parameter.Count()) Fehler($"{k.Name}: nimmt nur vom Kopf — [Kopf] fehlt", p);
        }

        private static string? Kreis(Form f)
        {
            var fertig = new HashSet<string>();
            bool Geh(string n, HashSet<string> weg)
            {
                if (fertig.Contains(n)) return false;
                if (!weg.Add(n)) return true;
                var kreis = f.Knoten.First(k => k.Name == n).Nimmt.Select(z => z.Knoten).OfType<string>().Any(v => Geh(v, weg));
                weg.Remove(n);
                fertig.Add(n);
                return kreis;
            }
            return f.Knoten.Select(k => k.Name).FirstOrDefault(n => Geh(n, new HashSet<string>()));
        }
    }
}
