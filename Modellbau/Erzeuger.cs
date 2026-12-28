using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Modellbau;

/// <summary>Was Bractor schon hat und das Modell (noch) nicht beschreibt.</summary>
/// <param name="Typen">Typnamen außerhalb der erzeugten Dateien (Queries und Antworten der Leseseite, Kataloge).</param>
/// <param name="Rechte">Je Akteur die Commands ohne Ziel, die er in Bractor darf: die Graphen kommen noch von dort, also auch, wer sie anstößt.</param>
/// <param name="Namespaces">Für die <c>using</c> der Akteure.</param>
/// <param name="Uebersetzungen">Der Text von Bractors Datei je Bereich; die des Modells stehen dahinter.</param>
public sealed record Umgebungswissen(IReadOnlySet<string> Typen, IReadOnlyDictionary<string, string[]> Rechte, IReadOnlyCollection<string> Namespaces, IReadOnlyDictionary<string, string> Uebersetzungen);

/// <param name="Dateien">Pfad in der Solution → Text.</param>
/// <param name="Bloecke">Karte des Editors (<c>decide:…</c>, <c>apply:…</c>, <c>uebersetzung:…</c>) → ihr Code: daran zeigt sich, was sich geändert hat.</param>
/// <param name="Akteure">Je Akteur die Commands, die er hineingeben darf.</param>
/// <param name="Unbekannt">Was das Modell nennt und dieser Stand von Bractor nicht kennt.</param>
public sealed record Erzeugnis(IReadOnlyDictionary<string, string> Dateien, IReadOnlyDictionary<string, string> Bloecke, IReadOnlyDictionary<string, string[]> Akteure, IReadOnlyList<string> Unbekannt);

/// <summary>
/// STUFE 1: Modell → API. Schreibt die Aggregate mit ihren Nachrichten, Decide und Apply, „wenn X, dann Y“ und die Rechte der Akteure — genau in den Formen, die ein Mensch auch
/// schriebe. Er deutet nichts: Fehlt im Modell etwas, fehlt es im Code, und der Compiler bzw. ein Analyzer sagt es. Jeder Rumpf steht unter <c>#line</c> mit der Id seiner Karte.
/// </summary>
public sealed partial class Erzeuger
{
    public const string Kopf = "// Aus dem Modell des Bractor-editors erzeugt (Modellbau) — nicht von Hand ändern.\n";
    public const string Eigene = "// ── Aus dem Modell des Bractor-editors: wenn X, dann Y ──";

    private static readonly Dictionary<string, (string Datei, string Marke)> Arten = new()
    {
        ["command"] = ("Commands", ""), ["event"] = ("Events", "IEvent"), ["rejection"] = ("Events", "ITransientEvent"), ["query"] = ("Queries", "IQuery"),
        ["queryresponse"] = ("Responses", "IQueryResponse"), ["valueobject"] = ("ValueObjects", ""),
    };

    [GeneratedRegex(@"[\p{L}_][\w]*(?:\.[\p{L}_][\w]*)*")] private static partial Regex Typname();
    [GeneratedRegex(@"^(?:\w+\.)*Id<(?:\w+\.)*(\w+)>\??$")] private static partial Regex IdTyp();

    private readonly JsonNode _m;
    private readonly Umgebungswissen _w;
    private readonly Dictionary<string, JsonNode> _records;
    private readonly Dictionary<string, string> _ort = new();
    private readonly SortedDictionary<string, string> _dateien = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, string> _bloecke = new(StringComparer.Ordinal);
    private readonly List<string> _unbekannt = new();

    private Erzeuger(JsonNode m, Umgebungswissen w)
    {
        (_m, _w) = (m, w);
        _records = m.L("records").GroupBy(r => r.S("name")).ToDictionary(g => g.Key, g => g.Last());
        foreach (var x in new[] { "records", "enums", "aggregate", "readModels" }.SelectMany(c => m.L(c))) _ort[x.S("name")] = x.S("namespace");
    }

    public static Erzeugnis Erzeuge(JsonNode modell, Umgebungswissen w)
    {
        var e = new Erzeuger(modell, w);
        e.Nachrichten();
        foreach (var a in modell.L("aggregate").Where(IstDomaene)) e.Aggregat(a);
        e.WennXDannY();
        var akteure = e.Akteure();
        return new Erzeugnis(e._dateien, e._bloecke, akteure, e._unbekannt);
    }

    // ── Schreiben ──

    private static bool IstDomaene(JsonNode x) => x.S("namespace") is var n && n.StartsWith("Domain.") && !n.StartsWith("Domain.Projections");
    private static string Ein(string s, int n = 4) => string.Join('\n', s.Split('\n').Select(z => z.Trim().Length == 0 ? z : new string(' ', n) + z));
    private static string Doku(string? d) => string.IsNullOrEmpty(d) ? "" : "/// <summary>" + (Regex.Replace(d.Split("\n\n")[0], @"\s*\n\s*", " ") is var t && t.Contains("&lt;") ? t : t.Replace("&", "&amp;")) + "</summary>\n";

    private void Datei(string ns, string name, string text)
    {
        var p = "Domain/" + ns["Domain.".Length..].Replace('.', '/') + "/" + name + ".cs";
        _dateien[p] = _dateien.TryGetValue(p, out var da) ? da + "\n" + text : Kopf + $"using Abstractions;\n\nnamespace {ns};\n\n" + text;
    }

    /// <summary>Ein Typ, so kurz wie eindeutig: im eigenen Namespace nackt, sonst ausgeschrieben.</summary>
    private string Typ(string t, string ns) => Typname().Replace(t, m => m.Value.Split('.')[^1] is var n && _ort.TryGetValue(n, out var o) && o != "" ? (o == ns ? n : o + "." + n) : m.Value);

    /// <summary>Ein Rumpf unter der Id seiner Karte: so findet ein Fehler des Compilers seine Zeile im Editor.</summary>
    private string Rumpf(string karte, string kopf, string rumpf)
    {
        _bloecke[karte] = kopf + "\n" + rumpf;
        return $"{kopf}\n{{\n#line 1 \"{Bau.Marke(karte)}\"\n{rumpf.TrimEnd()}\n#line default\n}}\n";
    }

    // ── Bausteine ──

    private void Nachrichten()
    {
        foreach (var r in _m.L("records").Where(r => IstDomaene(r) && Arten.ContainsKey(r.S("kind"))))
        {
            var ns = r.S("namespace");
            var (datei, marke) = Arten[r.S("kind")];
            var felder = r.L("felder").OrderBy(f => f.T("standard") is not null).Select(f => Typ(f.S("typ"), ns) + " " + f.S("name") + (f.T("standard") is { } s ? " = " + s : "")).ToList();
            if (r.S("kind") == "command") marke = r.T("aggregat") is { Length: > 0 } a ? $"ICommand<{Typ(a, ns)}>" + (r.B("istErzeugung") ? ", ICreationCommand" : "") : "ICommand";
            var kopf = $"public record {r.S("name")}(" + (felder.Count > 0 ? "\n    " + string.Join(",\n    ", felder) : "") + ")" + (marke == "" ? "" : " : " + marke);
            Datei(ns, datei, Doku(r.T("doku")) + kopf + (r.T("zusatz") is { Length: > 0 } z ? "\n{\n" + Ein(z) + "\n}\n" : ";\n"));
        }
        foreach (var e in _m.L("enums").Where(IstDomaene))
            Datei(e.S("namespace"), "Enums", Doku(e.T("doku")) + $"public enum {e.S("name")} {{ {string.Join(", ", e.Namen("werte"))} }}\n");
    }

    private void Aggregat(JsonNode a)
    {
        var (ns, n) = (a.S("namespace"), a.S("name"));
        string Feld(JsonNode f)
        {
            var t = Typ(f.S("typ"), ns);
            if (f.T("ausdruck") is { Length: > 0 } x) return $"public {t} {f.S("name")} => {x};";
            var s = f.T("standard") ?? (t == "string" ? "\"\"" : null);
            return $"public {t} {f.S("name")} {{ get; set; }}" + (s is null ? "" : $" = {s};");
        }
        Datei(ns, n, Doku(a.T("doku")) + $"public partial class {n} : IState\n{{\n" + Ein(string.Join('\n', a.L("state").Select(Feld))) + (a.T("stateZusatz") is { Length: > 0 } z ? "\n\n" + Ein(z) : "") + "\n}\n");

        string Param(JsonNode x, string sonst) => x.T("parameter") is { Length: > 0 } p ? p : sonst;
        var decides = _m.L("decider").Where(d => d.S("aggregat") == n).Select(d => Rumpf($"decide:{n}/{d.S("command")}",
            $"public IEnumerable<OneOf<{string.Join(", ", d.L("ergibt").Select(e => Typ(e.S("event"), ns)))}>> Decide({d.S("command")} {Param(d, "cmd")})", d.S("rumpf")));
        var applies = _m.L("applier").Where(x => x.S("aggregat") == n).Select(x => Rumpf($"apply:{n}/{x.S("event")}", $"public void Apply({x.S("event")} {Param(x, "evt")})", x.S("rumpf")));
        string Teil(string art, IEnumerable<string> l, string? zusatz) =>
            $"public partial class {n}\n{{\n    public partial class {art} : I{art}<{n}>\n    {{\n" + string.Join('\n', l) + (string.IsNullOrEmpty(zusatz) ? "" : "\n" + Ein(zusatz, 8) + "\n") + "    }\n}\n";
        Datei(ns, n + ".Decider", Teil("Decider", decides, a.T("deciderZusatz")));
        Datei(ns, n + ".Applier", Teil("Applier", applies, a.T("applierZusatz")));
    }

    /// <summary>Ein Event eines Aggregats wird ein Command an ein Aggregat; die Id des Aggregats, an dem es geschah, kommt aus der Herkunft. Je Aggregat des Ziels eine Datei.</summary>
    private void WennXDannY()
    {
        string Voll(string name) => $"global::{_ort[name]}.{name}";
        var je = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);
        foreach (var u in _m.L("uebersetzungen").Where(u => u["quelle"] is null))
        {
            if (!_records.TryGetValue(u.S("ein"), out var x) || !_records.TryGetValue(u.S("aus"), out var y) || x.S("kind") != "event" || y.S("aggregat") == "") continue;
            var quellen = x.L("felder").ToDictionary(f => f.S("name"), f => f.S("typ"));
            var herkunft = false;
            var args = new List<string>();
            foreach (var f in y.L("felder"))
            {
                if (u.L("felder").FirstOrDefault(k => k.S("ziel") == f.S("name")) is not { } z || z.B("standard")) continue;   // offen: der Compiler nennt den Parameter
                var (q, id) = (z.S("quelle"), IdTyp().Match(f.S("typ")));
                string a;
                if (q == "@id") { herkunft = true; a = id.Success ? $"h.Id<{Voll(id.Groups[1].Value)}>()" : "h.Stream"; }
                else a = id.Success && quellen.GetValueOrDefault(q) == "Guid" ? $"new(source.{q})" : f.S("typ") == "Guid" && quellen.GetValueOrDefault(q)?.Contains("Id<") == true ? $"source.{q}.Wert" : $"source.{q}";
                args.Add($"{f.S("name")}: {a}");
            }
            var karte = "uebersetzung:" + u.S("name");
            var klasse = $"public sealed class {u.S("name")}({Voll(u.S("ein"))} source{(herkunft ? ", global::Abstractions.Herkunft h" : "")}) : global::Abstractions.ITranslate<{Voll(u.S("ein"))}, {Voll(u.S("aus"))}>";
            var rechnung = $"    public {Voll(u.S("aus"))} Translate() => new({string.Join(", ", args)});";
            _bloecke[karte] = klasse + "\n" + rechnung;
            if (!je.TryGetValue(y.S("aggregat"), out var sb)) je[y.S("aggregat")] = sb = new StringBuilder();
            sb.Append('\n').Append(Doku(u.T("doku"))).Append($"{klasse}\n{{\n#line 1 \"{Bau.Marke(karte)}\"\n{rechnung}\n#line default\n}}\n");
        }
        foreach (var (a, sb) in je)
            _dateien[$"Domain.Uebersetzungen/{a}/Uebersetzungen.cs"] = _w.Uebersetzungen.GetValueOrDefault(a, $"namespace Domain.Uebersetzungen.{a};\n") + "\n" + Eigene + "\n" + sb;
    }

    private IReadOnlyDictionary<string, string[]> Akteure()
    {
        var ohneZiel = _records.Values.Where(r => r.S("kind") == "command" && r.S("aggregat") == "").Select(r => r.S("name")).ToHashSet();
        var da = _records.Values.Where(r => IstDomaene(r) && Arten.ContainsKey(r.S("kind"))).Select(r => r.S("name")).Concat(_w.Typen).Where(t => !ohneZiel.Contains(t)).ToHashSet();
        var aus = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        var texte = new List<string>();
        foreach (var a in _m.L("akteure").GroupBy(a => a.S("name")).Select(g => g.Last()))
        {
            var (n, z) = (a.S("name"), new List<string>());
            foreach (var (marke, liste) in new[] { ("IDarf", "darf"), ("IHoert", "hoert") })
                foreach (var t in a.Namen(liste))
                    if (da.Contains(t)) z.Add($"{marke}<{t}>"); else _unbekannt.Add($"{n}: {t}");
            var kopf = _w.Rechte.GetValueOrDefault(n, []);
            z.AddRange(kopf.Select(t => $"IDarf<{t}>"));
            aus[n] = a.Namen("darf").Where(t => da.Contains(t) && _records.TryGetValue(t, out var r) && r.S("kind") == "command").Concat(kopf).Order(StringComparer.Ordinal).ToArray();
            texte.Add(Doku(a.T("doku")) + $"public sealed record {n} : IAkteur" + string.Concat(z.Select(x => ",\n    " + x)) + ";\n");
        }
        var usings = _w.Namespaces.Concat(_m.L("aggregate").Select(a => a.S("namespace"))).Distinct().Order(StringComparer.Ordinal);
        _dateien["Domain.Akteure/Akteure.cs"] = Kopf + "using Abstractions;\n" + string.Concat(usings.Select(u => $"using {u};\n")) + "\nnamespace Domain.Akteure;\n\n" + string.Join('\n', texte);
        return aus;
    }
}
