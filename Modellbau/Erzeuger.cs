using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Modellbau;

/// <summary>Was Bractor schon hat und das Modell (noch) nicht beschreibt.</summary>
/// <param name="Usings">Je Katalog, den Bractor schon hat, was seine Dateien einbinden: Welches Paket ein Rumpf braucht, steht nicht im Modell.</param>
/// <param name="Projekte">Die Projektdateien (Projektname → Text), an denen neue Kataloge hängen.</param>
public sealed record Umgebungswissen(IReadOnlyDictionary<string, string[]> Usings, IReadOnlyDictionary<string, string> Projekte);

/// <param name="Dateien">Pfad in der Solution → Text.</param>
/// <param name="Bloecke">Karte des Editors (<c>decide:…</c>, <c>apply:…</c>, <c>uebersetzung:…</c>) → ihr Code: daran zeigt sich, was sich geändert hat.</param>
/// <param name="Akteure">Je Akteur die Commands und Fragen, die er hineingeben darf.</param>
/// <param name="Fragen">Die Queries des Modells.</param>
/// <param name="Unbekannt">Was aus dem Modell noch nicht mitläuft: was dieser Stand von Bractor nicht kennt und Vorgänge, in denen noch etwas offen ist.</param>
/// <param name="Umgebungen">Je Umgebung des Modells, was in ihr läuft und womit.</param>
public sealed record Erzeugnis(IReadOnlyDictionary<string, string> Dateien, IReadOnlyDictionary<string, string> Bloecke, IReadOnlyDictionary<string, string[]> Akteure, IReadOnlyList<string> Fragen, IReadOnlyList<string> Unbekannt,
    IReadOnlyDictionary<string, Laufwerte> Umgebungen);

/// <param name="Vorgaenge">Die Vorgänge, deren Werte hier alle festgelegt sind.</param>
/// <param name="Graphen">Die Instanzen der Graphen, nur aus einer Sim-Umgebung: Eine Funktion tut wirklich etwas, und die Werte von prod zeigen auf echte Ordner.</param>
public sealed record Laufwerte(SortedDictionary<string, JsonObject> Vorgaenge, SortedDictionary<string, JsonObject> Graphen);

/// <summary>
/// STUFE 1: Modell → API. Schreibt die Aggregate mit ihren Nachrichten, Decide und Apply, die Kataloge mit Funktionen und Graphen, die Übersetzungen, die Vorgänge, die Leseseite (Read-Models, Stores, Projektionen, Reader) und die Rechte der Akteure — genau in den Formen, die ein Mensch auch
/// schriebe. Er deutet nichts: Fehlt im Modell etwas, fehlt es im Code, und der Compiler bzw. ein Analyzer sagt es. Jeder Rumpf steht unter <c>#line</c> mit der Id seiner Karte.
/// </summary>
public sealed partial class Erzeuger
{
    public const string Kopf = "// Aus dem Modell des Bractor-editors erzeugt (Modellbau) — nicht von Hand ändern.\n";

    private static readonly Dictionary<string, (string Datei, string Marke)> Arten = new()
    {
        ["command"] = ("Commands", ""), ["event"] = ("Events", "IEvent"), ["rejection"] = ("Events", "ITransientEvent"), ["query"] = ("Queries", "IQuery"),
        ["queryresponse"] = ("Responses", "IQueryResponse"), ["valueobject"] = ("ValueObjects", ""), ["konfig"] = ("Konfigs", ""),
    };

    [GeneratedRegex(@"[\p{L}_][\w]*(?:\.[\p{L}_][\w]*)*")] private static partial Regex Typname();
    [GeneratedRegex(@"^(?:\w+\.)*Id<(?:\w+\.)*(\w+)>\??$")] private static partial Regex IdTyp();

    [GeneratedRegex(@"^(?:IReadOnlyList|IReadOnlyCollection|IEnumerable|List)<(.+)>$")] private static partial Regex Liste();

    private readonly JsonNode _m;
    private readonly Umgebungswissen _w;
    private readonly Dictionary<string, JsonNode> _records;
    private readonly Dictionary<string, string> _ort = new();
    private readonly SortedDictionary<string, string> _dateien = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, string> _bloecke = new(StringComparer.Ordinal);
    private readonly List<string> _unbekannt = new();
    /// <summary>Was eine Übersetzung oder der Kopf eines Graphen nimmt: Nur solche Commands ohne Ziel darf jemand hineingeben.</summary>
    private HashSet<string> _genommen = new();
    private readonly SortedDictionary<string, Laufwerte> _umgebungen = new(StringComparer.Ordinal);

    private Erzeuger(JsonNode m, Umgebungswissen w)
    {
        (_m, _w) = (m, w);
        _records = m.L("records").GroupBy(r => r.S("name")).ToDictionary(g => g.Key, g => g.Last());
        foreach (var x in new[] { "records", "enums", "aggregate", "readModels", "bausteinFunktionen", "graphen" }.SelectMany(c => m.L(c))) _ort[x.S("name")] = x.S("namespace");
        foreach (var q in m.L("ohneEingang")) foreach (var n in q.Namen("meldet")) _ort.TryAdd(n, q.B("framework") ? "Abstractions" : q.S("namespace"));
        foreach (var (u, _) in m["umgebungen"] as JsonObject ?? []) _umgebungen[u] = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
    }

    public static Erzeugnis Erzeuge(JsonNode modell, Umgebungswissen w)
    {
        var e = new Erzeuger(modell, w);
        e.Nachrichten();
        foreach (var a in modell.L("aggregate").Where(IstDomaene)) e.Aggregat(a);
        e.Kataloge();
        e.Uebersetzungen();
        foreach (var v in modell.L("vorgaenge")) e.Vorgang(v);
        e.Leseseite();
        var akteure = e.Akteure();
        return new Erzeugnis(e._dateien, e._bloecke, akteure, e._records.Values.Where(r => r.S("kind") == "query").Select(r => r.S("name")).Order(StringComparer.Ordinal).ToList(), e._unbekannt, e._umgebungen);
    }

    // ── Schreiben ──

    public static bool IstKatalog(string ns) => ns.EndsWith(".Katalog") && ns != "Core.Katalog";      // der des Frameworks kommt aus Bractor
    public const string Lesen = "Domain.Projections", Stores = "Domain.Infrastructure";      // die Leseseite: ihre Formen und die Umsetzungen der Stores
    private static bool IstLeseseite(JsonNode x) => x.S("namespace") is var n && (n == Lesen || n.StartsWith(Lesen + "."));
    private static bool HatNachrichten(JsonNode x) => IstDomaene(x) || IstLeseseite(x) || IstKatalog(x.S("namespace"));
    private static bool IstDomaene(JsonNode x) => x.S("namespace") is var n && n.StartsWith("Domain.") && !IstLeseseite(x);
    private static string Ein(string s, int n = 4) => string.Join('\n', s.Split('\n').Select(z => z.Trim().Length == 0 ? z : new string(' ', n) + z));
    private static string Doku(string? d) => string.IsNullOrEmpty(d) ? "" : "/// <summary>" + (Regex.Replace(d.Split("\n\n")[0], @"\s*\n\s*", " ") is var t && t.Contains("&lt;") ? t : t.Replace("&", "&amp;")) + "</summary>\n";

    private void Datei(string ns, string name, string text)
    {
        var projekt = IstKatalog(ns) ? ns : new[] { Lesen, Stores }.FirstOrDefault(l => ns == l || ns.StartsWith(l + ".")) ?? "Domain";
        var p = (projekt + "/" + ns[projekt.Length..].TrimStart('.').Replace('.', '/')).TrimEnd('/') + "/" + name + ".cs";
        var usings = string.Concat(new[] { "Abstractions" }.Concat(projekt is Lesen or Stores ? LeseUsings(projekt) : _w.Usings.GetValueOrDefault(ns, [])).Distinct().Select(u => $"using {u};\n"));
        _dateien[p] = _dateien.TryGetValue(p, out var da) ? da + "\n" + text : Kopf + usings + $"\nnamespace {ns};\n\n" + text;
    }

    /// <summary>Ein Typ, so kurz wie eindeutig: im eigenen Namespace nackt, sonst ausgeschrieben.</summary>
    private string Typ(string t, string ns) => Typname().Replace(t, m => m.Value.Split('.')[^1] is var n && _ort.TryGetValue(n, out var o) && o != "" ? (o == ns ? n : o + "." + n) : m.Value);

    /// <summary>Ein Rumpf unter der Id seiner Karte: so findet ein Fehler des Compilers seine Zeile im Editor.</summary>
    private string Rumpf(string karte, string kopf, string rumpf)
    {
        _bloecke[karte] = kopf + "\n" + rumpf;
        return $"#line 1 \"{Bau.Marke(karte)}\"\n{kopf}\n{{\n#line 1 \"{Bau.Marke(karte)}\"\n{rumpf.TrimEnd()}\n#line default\n}}\n";
    }

    // ── Bausteine ──

    private void Nachrichten()
    {
        foreach (var r in _m.L("records").Where(r => HatNachrichten(r) && Arten.ContainsKey(r.S("kind"))))
        {
            var ns = r.S("namespace");
            var (datei, marke) = Arten[r.S("kind")];
            var felder = r.L("felder").OrderBy(f => f.T("standard") is not null).Select(f => Typ(f.S("typ"), ns) + " " + f.S("name") + (f.T("standard") is { } s ? " = " + s : "")).ToList();
            if (r.S("kind") == "command") marke = r.T("aggregat") is { Length: > 0 } a ? $"ICommand<{Typ(a, ns)}>" + (r.B("istErzeugung") ? ", ICreationCommand" : "") : "ICommand";
            var kopf = $"public record {r.S("name")}(" + (felder.Count > 0 ? "\n    " + string.Join(",\n    ", felder) : "") + ")" + (marke == "" ? "" : " : " + marke);
            Datei(ns, datei, Doku(r.T("doku")) + kopf + (r.T("zusatz") is { Length: > 0 } z ? "\n{\n" + Ein(z) + "\n}\n" : ";\n"));
        }
        foreach (var e in _m.L("enums").Where(HatNachrichten))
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
        foreach (var q in a.L("fragen").Select(f => f.S("query")).Where(q => !Regex.IsMatch(a.T("deciderZusatz") ?? "", $@"\bFrage\(\s*{Regex.Escape(q)}\b"))) _unbekannt.Add($"Aggregat {n}: die Frage {q} hat keinen Code");
        string Teil(string art, IEnumerable<string> l, string? zusatz) =>
            $"public partial class {n}\n{{\n    public partial class {art} : I{art}<{n}>\n    {{\n" + string.Join('\n', l) + (string.IsNullOrEmpty(zusatz) ? "" : "\n" + Ein(zusatz, 8) + "\n") + "    }\n}\n";
        Datei(ns, n + ".Decider", Teil("Decider", decides, a.T("deciderZusatz")));
        Datei(ns, n + ".Applier", Teil("Applier", applies, a.T("applierZusatz")));
    }

    private string Voll(string name) => $"global::{_ort.GetValueOrDefault(name, "Domain")}.{name}";
    private static string Kurz(string typ) => typ.TrimEnd('?').Split('.')[^1];
    private static string FeldTyp(JsonNode record, string feld) => record.L("felder").FirstOrDefault(f => f.S("name") == feld).S("typ");

    /// <summary>Ein Wert vom Typ <paramref name="von"/> als <paramref name="nach"/>: <c>Guid</c> ⇄ <c>Id&lt;T&gt;</c>, und ein Datentyp in einen anderen mit denselben Feldern, Feld für Feld. Sonst er selbst:
    /// passt er nicht, sagt es der Compiler.</summary>
    private static bool Passend(string a, string b) => Kurz(a) == Kurz(b);
    private string Wandle(string von, string nach, string x)
    {
        if (IdTyp().IsMatch(nach) && von == "Guid") return $"new({x})";
        if (nach == "Guid" && IdTyp().IsMatch(von)) return x + ".Wert";
        if (Kurz(von) != Kurz(nach) && Liste().Match(von) is { Success: true } a && Liste().Match(nach) is { Success: true } b && !Passend(a.Groups[1].Value, b.Groups[1].Value))
            return $"global::System.Linq.Enumerable.ToList(global::System.Linq.Enumerable.Select({x}, y => {Wandle(a.Groups[1].Value, b.Groups[1].Value, "y")}))";
        if (Kurz(von) == Kurz(nach) || !_records.TryGetValue(Kurz(von), out var v) || !_records.TryGetValue(Kurz(nach), out var n) || v.S("kind") != "valueobject" || n.S("kind") != "valueobject") return x;
        var felder = n.L("felder").Select(f => (Name: f.S("name"), Typ: f.S("typ"))).ToList();
        if (felder.Any(f => FeldTyp(v, f.Name) is var t && Kurz(t) != Kurz(f.Typ) && Wandle(t, f.Typ, "") == "")) return x;
        return $"new {Voll(Kurz(nach))}({string.Join(", ", felder.Select(f => $"{f.Name}: {Wandle(FeldTyp(v, f.Name), f.Typ, $"{x}.{f.Name}")}"))})";
    }

    /// <summary>
    /// Die Übersetzungen, Feld für Feld, je Bereich ihres Ziels eine Datei. Was sie nimmt: ein Event („wenn X, dann Y“; die Id des Aggregats, an dem es geschah, kommt aus der Herkunft), den Wert eines
    /// Knotens (<c>quelle</c>; dazu wahlweise Felder des Kopfs), eine Meldung oder einen Command ohne Ziel.
    /// </summary>
    private void Uebersetzungen()
    {
        var je = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);
        // Was an einem Graphen hängt, der noch offen ist, wartet mit ihm: seine Übersetzungen, und was nur zu seinem Kopf führt.
        var laufen = _m.L("uebersetzungen").Where(u => u["quelle"] is not JsonObject q || _m.L("graphen").FirstOrDefault(g => g.S("name") == q.S("graph")) is not { } g || GibtEs(g)).ToList();
        for (var vorher = -1; vorher != laufen.Count;)
        {
            vorher = laufen.Count;
            _genommen = laufen.Where(u => u["quelle"] is not JsonObject).Select(u => u.S("ein")).Concat(_m.L("graphen").Where(GibtEs).Select(g => g.S("eingang"))).ToHashSet();
            laufen = laufen.Where(u => _records.GetValueOrDefault(u.S("aus")) is not { } z || z.S("kind") != "command" || z.S("aggregat") != "" || _genommen.Contains(u.S("aus"))).ToList();
        }
        foreach (var u in laufen)
        {
            var (name, ein, aus) = (u.S("name"), u.S("ein"), u.S("aus"));
            if (!_records.TryGetValue(aus, out var y) || y.S("kind") != "command" || !_ort.ContainsKey(ein)) { _unbekannt.Add($"Übersetzung {name}: {(_ort.ContainsKey(ein) ? aus + " ist kein Command" : ein + " gibt es nicht")}"); continue; }
            var x = _records.GetValueOrDefault(ein);
            var graph = u["quelle"] is JsonObject q0 ? _m.L("graphen").FirstOrDefault(g => g.S("name") == q0.S("graph")) : null;
            if (u["quelle"] is JsonObject && graph is null) { _unbekannt.Add($"Übersetzung {name}: den Graphen {u["quelle"].S("graph")} gibt es nicht"); continue; }
            var kopf = graph is null ? null : _records.GetValueOrDefault(graph.S("eingang"));
            var (herkunft, mitKopf, args) = (false, false, new List<string>());
            foreach (var f in y.L("felder"))
            {
                if (u.L("felder").FirstOrDefault(k => k.S("ziel") == f.S("name")) is not { } z || z.B("standard")) continue;   // offen: der Compiler nennt den Parameter
                var q = z.S("quelle");
                string wert;
                if (q == "@id") { herkunft = true; wert = IdTyp().Match(f.S("typ")) is { Success: true } id ? $"h.Id<{Voll(id.Groups[1].Value)}>()" : "h.Stream"; }
                else if (kopf is not null && q.StartsWith("Kopf.", StringComparison.OrdinalIgnoreCase)) { mitKopf = true; wert = Wandle(FeldTyp(kopf, q[5..]), f.S("typ"), "kopf." + q[5..]); }
                else wert = Wandle(x is null ? "" : FeldTyp(x, q), f.S("typ"), "source." + q);
                args.Add($"{f.S("name")}: {wert}");
            }
            var karte = "uebersetzung:" + name;
            var von = graph is null ? "" : $"[global::Abstractions.Von<{Voll(graph.S("name"))}>(nameof({Voll(graph.S("name"))}.{u["quelle"].S("knoten")}))] ";
            var klasse = $"public sealed class {name}({von}{Voll(ein)} source{(mitKopf ? $", {Voll(kopf!.S("name"))} kopf" : "")}{(herkunft ? ", global::Abstractions.Herkunft h" : "")}) : global::Abstractions.ITranslate<{Voll(ein)}, {Voll(aus)}>";
            var rechnung = $"    public {Voll(aus)} Translate() => new({string.Join(", ", args)});";
            _bloecke[karte] = klasse + "\n" + rechnung;
            var bereich = y.S("aggregat") is { Length: > 0 } a ? a : y.S("namespace").Split('.') is var teile && teile[^1] == "Katalog" ? teile[^2] : teile[^1];
            if (!je.TryGetValue(bereich, out var sb)) je[bereich] = sb = new StringBuilder();
            sb.Append('\n').Append(Doku(u.T("doku"))).Append($"#line 1 \"{Bau.Marke(karte)}\"\n{klasse}\n{{\n{rechnung}\n}}\n#line default\n");
        }
        foreach (var (a, sb) in je) _dateien[$"Domain.Uebersetzungen/{a}/Uebersetzungen.cs"] = Kopf + $"namespace Domain.Uebersetzungen.{a};\n" + sb;
    }

    // ── Kataloge: Funktionen mit Signatur, ihre Technik, Graphen ──

    private void Kataloge()
    {
        foreach (var f in _m.L("bausteinFunktionen").Where(f => IstKatalog(f.S("namespace")))) if (f.B("klasse")) Funktion(f); else Technik(f);
        if (_m.L("bausteinFunktionen").Where(f => f.B("klasse") && string.IsNullOrWhiteSpace(f.T("rumpf"))).Select(f => f.S("name")).ToList() is { Count: > 0 } leer) _unbekannt.Add("Funktionen ohne Code: " + string.Join(", ", leer));
        foreach (var g in _m.L("graphen").Where(g => IstKatalog(g.S("namespace")))) GibtEs(g);
        foreach (var q in _m.L("ohneEingang").Where(q => !q.B("framework"))) _unbekannt.Add($"Quelle {q.S("name")}: eigene Quellen erzeugt Bractor noch nicht");
        // Ein Katalog, den Bractor noch nicht hat: sein Projekt, und eine Referenz bei den Übersetzungen, der einen Naht zwischen Katalogen und Domäne.
        const string naht = "Domain.Uebersetzungen";
        foreach (var k in _dateien.Keys.Where(p => IstKatalog(p.Split('/')[0])).Select(p => p.Split('/')[0]).Distinct().Where(k => !_w.Projekte.ContainsKey(k)).ToList())
        {
            string Referenz(string projekt, string mehr = "") => $"        <ProjectReference Include=\"..\\{projekt}\\{projekt}.csproj\"{mehr} />\n";
            _dateien[$"{k}/{k}.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\">\n    <PropertyGroup>\n        <TargetFramework>net9.0</TargetFramework>\n        <ImplicitUsings>enable</ImplicitUsings>\n        <Nullable>enable</Nullable>\n"
                + "    </PropertyGroup>\n    <ItemGroup>\n" + Referenz("Domain.SourceGeneration", " OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\"") + Referenz("Abstractions") + "    </ItemGroup>\n</Project>\n";
            var csproj = _dateien.GetValueOrDefault($"{naht}/{naht}.csproj") ?? _w.Projekte[naht];
            _dateien[$"{naht}/{naht}.csproj"] = csproj[..csproj.LastIndexOf("</Project>", StringComparison.Ordinal)] + "    <ItemGroup>\n" + Referenz(k) + "    </ItemGroup>\n</Project>\n";
        }
    }

    private string Ctor(JsonNode f, string ns) => f.L("konstruktor").ToList() is { Count: > 0 } k ? $"({string.Join(", ", k.Select(x => Typ(x.S("typ"), ns) + " " + x.S("name")))})" : "";

    private void Funktion(JsonNode f)
    {
        var (ns, name, rumpf) = (f.S("namespace"), f.S("name"), f.T("rumpf"));
        if (f["nimmt"] is null || f["gibt"] is null) { _unbekannt.Add($"Funktion {name}: keine Signatur"); return; }
        var gibt = f.L("gibt").Select(g => Typ(g.S("typ"), ns)).ToList();
        var wert = gibt.Count == 1 ? gibt[0] : $"OneOf<{string.Join(", ", gibt)}>";
        var wartet = rumpf?.Contains("await ") == true;
        var typ = f.B("strom") ? $"{(wartet ? "IAsyncEnumerable" : "IEnumerable")}<{wert}>" : wartet ? $"Task<{wert}>" : wert;
        var kopf = $"public {(wartet ? "async " : "")}{typ} Fuehre({string.Join(", ", f.L("nimmt").Select(p => Typ(p.S("typ"), ns) + " " + p.S("name") + (p.T("standard") is { } s ? " = " + s : "")))})";
        Datei(ns, name, Doku(f.T("doku")) + $"public sealed class {name}{Ctor(f, ns)} : IFunktion\n{{\n" + Rumpf("funktion:" + name, kopf, string.IsNullOrWhiteSpace(rumpf) ? $"throw new NotImplementedException(\"{name} hat noch keinen Code\");" : rumpf) + "}\n");
    }

    /// <summary>Technik hinter einer Funktion: die Schnittstelle, die ihr Konstruktor nimmt, und ihre Umsetzungen.</summary>
    private void Technik(JsonNode f)
    {
        var (ns, name) = (f.S("namespace"), f.S("name"));
        string Kopf(JsonNode m) => $"{Typ(m.S("rueckgabe"), ns)} {m.S("name")}({string.Join(", ", m.L("parameter").Select(p => Typ(p.S("typ"), ns) + " " + p.S("name")))})";
        Datei(ns, name, Doku(f.T("doku")) + $"public interface {name}\n{{\n" + Ein(string.Join('\n', f.L("methoden").Select(m => Kopf(m) + ";"))) + "\n}\n");
        foreach (var u in f.L("umsetzungen"))
            Datei(ns, u.S("name"), Doku(u.T("doku")) + $"public sealed class {u.S("name")}{Ctor(u, ns)} : {name}\n{{\n" + string.Join('\n', f.L("methoden").Select(m =>
            {
                var rumpf = u.L("rumpfe").FirstOrDefault(r => r.S("methode") == m.S("name")).T("rumpf");
                return Rumpf($"umsetzung:{u.S("name")}/{m.S("name")}", "public " + (rumpf?.Contains("await ") == true ? "async " : "") + Kopf(m), string.IsNullOrWhiteSpace(rumpf) ? $"throw new NotImplementedException(\"{u.S("name")}.{m.S("name")} hat noch keinen Code\");" : rumpf);
            })) + "}\n");
    }

    /// <summary>
    /// Ein Graph. Woher jeder Parameter seinen Wert bekommt, steht im Modell (<c>bindung</c>), auch wo der Editor es ausgerechnet hat: Hier wird nichts geraten. <c>[Nimmt]</c> steht überall, wo der Typ es nicht
    /// schon eindeutig sagt.
    /// </summary>
    private void Graph(JsonNode g)
    {
        _graphen[g.S("name")] = false;      // bis er steht; so endet auch ein Kreis
        var (ns, name, kopf, offen, zeilen) = (g.S("namespace"), g.S("name"), g.S("eingang"), new List<string>(), new List<string>());
        var knoten = g.L("knoten").ToDictionary(k => k.S("name"));
        foreach (var k in g.L("knoten"))
        {
            var (a, von) = (new List<string>(), k.Namen("von").Where(knoten.ContainsKey).ToList());
            if (_m.L("graphen").FirstOrDefault(x => x.S("name") == Kurz(k.S("typ"))) is { } teil && !GibtEs(teil)) offen.Add($"{k.S("name")} wartet auf den Graphen {teil.S("name")}");
            if (k.B("kopf")) a.Add("[Kopf]");
            if (von.Count > 0) a.Add($"[Von({string.Join(", ", von.Select(v => $"nameof({v})"))})]");
            foreach (var p in Nimmt(k.S("typ")))
            {
                var (n, b) = (p.S("name"), k["bindung"]?[p.S("name")]);
                if (b is null) { if (p.T("standard") is null) offen.Add($"{k.S("name")}.{n} ist offen"); }
                else if (b.B("konfig")) a.Add($"[Nimmt(\"{n}\", Umgebung = true)]");
                else if (b.S("von") is { Length: > 0 } v)
                {
                    var feld = b.T("feld");
                    if (feld is not null || von.SelectMany(q => Gibt(knoten.GetValueOrDefault(q).S("typ"))).Count(o => Kurz(o.Typ) == Kurz(p.S("typ"))) != 1)
                        a.Add($"[Nimmt(\"{n}\", Aus = nameof({v}){(feld is null ? "" : $", Feld = \"{feld}\"")})]");
                }
                else if (b.S("kopf") == "*") { if (von.Count > 0) a.Add($"[Nimmt(\"{n}\", Kopf = \"*\")]"); }
                else if (b.S("kopf") is { Length: > 0 } f && !(von.Count == 0 && f.Equals(n, StringComparison.OrdinalIgnoreCase) && !_records.ContainsKey(Kurz(p.S("typ")))))
                    a.Add($"[Nimmt(\"{n}\", Kopf = nameof({Voll(kopf)}.{f}))]");
            }
            a.AddRange(g.L("gibt").Where(o => o.S("von") == k.S("name")).Select(o => $"[Ausgang<{Typ(Gibt(k.S("typ")).FirstOrDefault(x => x.Name == o.S("aus")).Typ ?? "object", ns)}>]"));
            zeilen.Add($"{string.Join(' ', a)} {Typ(k.S("typ"), ns)} {k.S("name")}");
        }
        if (kopf == "") offen.Add("kein Kopf");
        if (offen.Count > 0) { _unbekannt.Add($"Graph {name}: {string.Join("; ", offen)}"); return; }
        _graphen[name] = true;
        var karte = "graph:" + name;
        _bloecke[karte] = string.Join('\n', zeilen);
        Datei(ns, "Graphen", Doku(g.T("doku")) + $"#line 1 \"{Bau.Marke(karte)}\"\npublic sealed record {name}(\n    {string.Join(",\n    ", zeilen)}) : IGraph<{Typ(kopf, ns)}>;\n#line default\n");

        foreach (var (umgebung, u) in _m["umgebungen"] as JsonObject ?? [])
            if (u?["umgebung"]?["Umgebung"].S("Art") == "Sim")
                foreach (var (_, mappe) in u["mappen"] as JsonObject ?? [])
                    foreach (var (instanz, i) in mappe?["graphen"] as JsonObject ?? [])
                        if (i.S("Graph") == name) { var o = (JsonObject)i!.DeepClone(); o.Remove("Rechner"); o.Remove("Mappe"); o.Remove("Token"); _umgebungen[umgebung].Graphen[instanz] = o; }
    }

    private readonly Dictionary<string, bool> _graphen = new();
    /// <summary>Steht dieser Graph im Code? Beim ersten Fragen wird er geschrieben, seine Teilgraphen vor ihm.</summary>
    private bool GibtEs(JsonNode g)
    {
        if (!_graphen.ContainsKey(g.S("name"))) Graph(g);
        return _graphen[g.S("name")];
    }

    private IEnumerable<JsonNode> Nimmt(string typ) => Baustein(typ) is not { } b ? [] : b["knoten"] is null ? b.L("nimmt") : _records.GetValueOrDefault(b.S("eingang")).L("felder");
    /// <summary>Was ein Knoten ausgibt: die Ausgaben seiner Funktion bzw. die erklärten Ausgänge seines Graphen.</summary>
    private IEnumerable<(string Name, string Typ)> Gibt(string typ) => Baustein(typ) is not { } b ? [] : b["knoten"] is null ? b.L("gibt").Select(o => (o.S("name"), o.S("typ")))
        : b.L("gibt").Select(o => (o.S("name"), Gibt(b.L("knoten").FirstOrDefault(k => k.S("name") == o.S("von")).S("typ")).FirstOrDefault(x => x.Name == o.S("aus")).Typ ?? ""));
    private JsonNode? Baustein(string typ) => _m.L("bausteinFunktionen").Concat(_m.L("graphen")).FirstOrDefault(f => f.S("name") == Kurz(typ));

    /// <summary>
    /// Ein Vorgang: Knoten mit demselben „wenn“ werden eine Methode (<c>Start</c> bzw. <c>Auf</c>), ihre Schritte ein Tupel; ein Feld aus einem früheren Event wird ein weiterer Parameter. Ist noch etwas
    /// offen (ein Feld ohne Herkunft), läuft er noch nicht mit; der Rest des Modells schon. Fehlen nur seine Werte in einer Umgebung, läuft er in dieser nicht.
    /// </summary>
    private void Vorgang(JsonNode v)
    {
        var (name, offen, werte) = (v.S("name"), new List<string>(), new List<(string Name, string Typ, string Knoten, string Feld)>());
        var gruppen = new List<(List<string> Wenn, List<string> Typen, List<string> Aus)>();
        (List<string> Wenn, List<string> Typen, List<string> Aus) Gruppe(List<string> wenn)
        {
            if (gruppen.FirstOrDefault(g => g.Wenn.SequenceEqual(wenn)) is { Wenn: not null } da) return da;
            gruppen.Add((wenn, [], []));
            return gruppen[^1];
        }
        var alsParameter = new Dictionary<List<string>, List<string>>();
        foreach (var k in v.L("knoten"))
        {
            var g = Gruppe(k.Namen("wenn").Order(StringComparer.Ordinal).ToList());
            if (g.Wenn.Count == 0) offen.Add($"{k.S("name")} hat kein Wenn");
            var parameter = alsParameter.TryGetValue(g.Wenn, out var p) ? p : alsParameter[g.Wenn] = [.. g.Wenn];
            var hin = Baue(k, k.S("command"), k["felder"], parameter);
            if (k.B("grenze")) { g.Typen.Add("KeinZurueck"); g.Aus.Add("new KeinZurueck()"); }
            if (k["zurueck"] is JsonObject z) { g.Typen.Add($"Schritt<{Voll(k.S("command"))}, {Voll(z.S("command"))}>"); g.Aus.Add($"({hin},\n        {Baue(k, z.S("command"), z["felder"], parameter)})"); }
            else { g.Typen.Add(Voll(k.S("command"))); g.Aus.Add(hin); }
        }
        foreach (var (art, liste) in new[] { ("Fertig", "fertig"), ("Abbruch", "abbruch") })
            foreach (var e in v.Namen(liste)) { var g = Gruppe([e]); g.Typen.Add(art); g.Aus.Add($"new {art}()"); }
        if (v.S("start") == "") offen.Add("kein Start-Event");
        if (gruppen.All(g => !g.Wenn.SequenceEqual([v.S("start")]))) offen.Add("auf den Start folgt nichts");

        var w = werte.DistinctBy(x => x.Name).ToList();
        if (offen.Count > 0) { _unbekannt.Add($"Vorgang {name}: {string.Join("; ", offen)}"); return; }
        if (w.Count > 0)
        {
            JsonObject? Aus(JsonNode? datei)
            {
                var o = new JsonObject();
                foreach (var x in w) if (datei?[x.Knoten]?[x.Feld] is { } wert && Voll_(x.Typ, wert)) o[x.Name] = wert.DeepClone(); else return null;
                return o;
            }
            foreach (var (umgebung, u) in _m["umgebungen"] as JsonObject ?? [])
                if (Aus(u?["mappen"]?[v.S("mappe")]?["vorgaenge"]?[name]) is { } da) _umgebungen[umgebung].Vorgaenge[name] = da;
        }

        var zeilen = gruppen.Select(g =>
        {
            var typ = g.Typen.Count == 1 ? g.Typen[0] : "(" + string.Join(", ", g.Typen) + ")";
            var ps = alsParameter.GetValueOrDefault(g.Wenn, g.Wenn);
            return $"public {typ} {(g.Wenn.SequenceEqual([v.S("start")]) ? "Start" : "Auf")}({string.Join(", ", ps.Select(e => Voll(e) + " " + Klein(e)))})\n    => {(g.Aus.Count == 1 ? g.Aus[0] : "(" + string.Join(",\n        ", g.Aus) + ")")};";
        });
        var karte = "vorgang:" + name;
        var kopf = $"public sealed partial class {name}{(w.Count > 0 ? $"({name}.Werte werte)" : "")} : IVorgang";
        var rumpf = string.Join("\n\n", zeilen) + (w.Count > 0 ? $"\n\n/// <summary>Was die Umgebung festlegt.</summary>\npublic sealed record Werte({string.Join(", ", w.Select(x => Typ(x.Typ, "") + " " + x.Name))});" : "");
        _bloecke[karte] = kopf + "\n" + rumpf + string.Concat(_umgebungen.Where(u => u.Value.Vorgaenge.ContainsKey(name)).Select(u => u.Key + u.Value.Vorgaenge[name].ToJsonString()));
        _dateien[$"Domain.Vorgaenge/{name}.cs"] = Kopf + "using Abstractions;\n\nnamespace Domain.Vorgaenge;\n\n" + Doku(v.T("doku")) + $"#line 1 \"{Bau.Marke(karte)}\"\n{kopf}\n{{\n{Ein(rumpf)}\n}}\n#line default\n";

        string Baue(JsonNode k, string command, JsonNode? belegt, List<string> parameter)
        {
            var args = new List<string>();
            foreach (var f in _records.GetValueOrDefault(command).L("felder"))
            {
                var (n, typ, q) = (f.S("name"), f.S("typ"), belegt?[f.S("name")]);
                if (q is null) { if (f.T("standard") is null) offen.Add($"{command}.{n} ist offen"); continue; }
                string x;
                if (q.S("neu") is { Length: > 0 } a) x = $"Neu<{Voll(a)}>()" + (typ == "Guid" ? ".Wert" : "");
                else if (q.B("konfig")) { werte.Add((k.S("name") + n, typ, k.S("name"), n)); x = "werte." + k.S("name") + n; }
                else if (q.T("wert") is { } fest) x = fest;
                else if (q.S("feld") == "@id") x = $"IdAus<{Voll(IdTyp().Match(typ) is { Success: true } id ? id.Groups[1].Value : _records.GetValueOrDefault(q.S("event")).S("aggregat"))}, {Voll(q.S("event"))}>()" + (typ == "Guid" ? ".Wert" : "");
                else
                {
                    if (!parameter.Contains(q.S("event"))) parameter.Add(q.S("event"));
                    x = Wandle(FeldTyp(_records.GetValueOrDefault(q.S("event"))!, q.S("feld")), typ, Klein(q.S("event")) + "." + q.S("feld"));
                }
                args.Add($"{n}: {x}");
            }
            return $"new {Voll(command)}({string.Join(", ", args)})";
        }
        static string Klein(string s) => "@" + char.ToLowerInvariant(s[0]) + s[1..];
        // Ein Datentyp ist festgelegt, wenn jedes seiner Pflichtfelder es ist.
        bool Voll_(string typ, JsonNode? wert) => wert is not null && wert.ToString() != "" && (!_records.TryGetValue(Kurz(typ), out var r) || r.S("kind") != "valueobject" || wert is JsonObject
            && r.L("felder").All(f => f.T("standard") is not null || f.S("typ").EndsWith('?') || Voll_(f.S("typ"), wert[f.S("name")])));
    }

    // ── Die Leseseite: Read-Models, Stores mit ihren Fähigkeiten, Projektionen, Reader ──

    /// <summary>Je Store-Klasse (docs/04 §4.3) die Basis seiner Umsetzung: was ihr Konstruktor nimmt und was er weitergibt.</summary>
    private static readonly Dictionary<int, (string Basis, string Nimmt, string Gibt)> Storebasis = new()
    {
        [1] = ("MartenStore", "IDocumentStore store", "store"), [2] = ("DateiZiel", "StoreOrte orte", "orte.Verzeichnis(nameof({0}))"), [3] = ("DateiSink", "StoreOrte orte", "orte.Verzeichnis(nameof({0}))"),
    };

    /// <summary>Ein Rumpf der Leseseite nennt Nachrichten und Datentypen jeder Domäne.</summary>
    private IEnumerable<string> LeseUsings(string projekt) => _m.L("records").Concat(_m.L("enums")).Concat(_m.L("readModels")).Where(r => IstDomaene(r) || IstLeseseite(r)).Select(r => r.S("namespace"))
        .Distinct().Order(StringComparer.Ordinal).Concat(projekt == Stores ? ["Core", "Marten"] : []);

    private void Leseseite()
    {
        foreach (var x in new[] { "readModels", "stores", "projektionen", "reader" }.SelectMany(c => _m.L(c)).Where(x => !IstLeseseite(x))) _unbekannt.Add($"{x.S("name")} liegt in {x.S("namespace")}; die Leseseite läuft nur unter {Lesen}");
        foreach (var r in _m.L("readModels").Where(IstLeseseite))
        {
            var ns = r.S("namespace");
            var felder = r.L("felder").Select(f => $"public {Typ(f.S("typ"), ns)} {f.S("name")} {{ get; init; }}" + (f.T("standard") is { } s ? $" = {s};" : ""));
            Datei(ns, "ReadModels", Doku(r.T("doku")) + $"public partial record {r.S("name")} : {(r.B("geteilt") ? "IGeteiltesReadModel" : "IReadModel")}\n{{\n" + Ein(string.Join('\n', felder)) + (r.T("zusatz") is { Length: > 0 } z ? "\n\n" + Ein(z) : "") + "\n}\n");
        }
        var faehigkeiten = new Dictionary<string, (string Typ, string Name)>();
        foreach (var s in _m.L("stores").Where(IstLeseseite)) Store(s, faehigkeiten);

        // Was ein Handle darf, steht in seiner Signatur: je Fähigkeit ein Parameter, benannt nach ihr (IFindModell findModell).
        string Darf(JsonNode h) => string.Concat(h.Namen("fns").Select(f => faehigkeiten.TryGetValue(f, out var x) ? $", {x.Typ} {char.ToLowerInvariant(x.Name[1])}{x.Name[2..]}" : ""));
        string Zusatz(JsonNode p) => p.T("zusatz") is { Length: > 0 } z ? "\n" + Ein(z) + "\n" : "";
        foreach (var p in _m.L("projektionen").Where(IstLeseseite))
        {
            var (ns, name) = (p.S("namespace"), p.S("name"));
            var aufs = new List<string>();
            foreach (var h in p.L("handles"))
            {
                var b = h["buendel"];
                var events = b is null ? [h.S("event")] : b.Namen("events").ToList();
                var rumpf = h.T("rumpf");
                if (string.IsNullOrWhiteSpace(rumpf)) { _unbekannt.Add($"Projektion {name}: {string.Join(" ⋈ ", events)} hat keinen Code"); continue; }
                var ein = b is null ? Typ(events[0], ns) : $"{(b.T("ueber") is { Length: > 0 } k ? $"[Ueber<{Typ(k, ns)}>] " : "")}Buendel<{string.Join(", ", events.Select(e => Typ(e, ns)))}>";
                aufs.Add(Rumpf($"projektion:{name}/{string.Join("+", events)}", $"public {(rumpf.Contains("await ") ? "async " : "")}Task Auf({ein} e, Herkunft h{Darf(h)})", rumpf));
            }
            if (aufs.Count > 0) Datei(ns, name, Doku(p.T("doku")) + (p.B("mindestensEinmal") ? "[MindestensEinmal]\n" : "") + $"public sealed class {name} : IProjektion\n{{\n" + string.Join('\n', aufs) + Zusatz(p) + "}\n");
        }
        foreach (var r in _m.L("reader").Where(IstLeseseite))
        {
            var (ns, name) = (r.S("namespace"), r.S("name"));
            var fragen = new List<string>();
            foreach (var h in r.L("handles"))
            {
                var antworten = h.Namen("responses").Select(a => Typ(a, ns)).ToList();
                if (antworten.Count == 0) { _unbekannt.Add($"Reader {name}: {h.S("query")} hat keine Antwort"); continue; }
                fragen.Add(Rumpf($"reader:{name}/{h.S("query")}", $"public async Task<{(antworten.Count == 1 ? antworten[0] : $"OneOf<{string.Join(", ", antworten)}>")}> Frage({Typ(h.S("query"), ns)} query{Darf(h)})",
                    Code(h, $"Reader {name}: {h.S("query")}")));
            }
            if (fragen.Count > 0) Datei(ns, name, Doku(r.T("doku")) + $"public sealed class {name} : IReader\n{{\n" + string.Join('\n', fragen) + Zusatz(r) + "}\n");
        }
    }

    /// <summary>Der Rumpf; ohne einen baut der Rest trotzdem, und wer ihn ruft, erfährt es.</summary>
    private string Code(JsonNode x, string was)
    {
        if (x.T("rumpf") is { } r && !string.IsNullOrWhiteSpace(r)) return r;
        _unbekannt.Add(was + " hat keinen Code");
        return $"throw new NotImplementedException(\"{was} hat noch keinen Code\");";
    }

    private static string Faehigkeit(JsonNode f) => f.T("faehigkeit") is { Length: > 1 } n ? n : "I" + Regex.Replace(f.S("name"), "Async$", "");

    /// <summary>Ein Store: je Funktion eine Fähigkeit (CQRS051), das Bündel aller, und seine Umsetzung.</summary>
    private void Store(JsonNode s, Dictionary<string, (string Typ, string Name)> faehigkeiten)
    {
        var (ns, name, impl) = (s.S("namespace"), s.S("name"), s["impl"]);
        foreach (var f in s.L("readFns").Where(f => f.S("rueckgabe") == "")) _unbekannt.Add($"Store {name}: {f.S("name")} hat keine Rückgabe");
        var fns = s.L("writeFns").Select(f => (F: f, Liest: false)).Concat(s.L("readFns").Where(f => f.S("rueckgabe") != "").Select(f => (F: f, Liest: true))).ToList();
        string Kopf(JsonNode f, bool liest, string ns) => $"Task{(liest ? $"<{Typ(f.S("rueckgabe"), ns)}>" : "")} {f.S("name")}({string.Join(", ", f.L("params").Select(p => Typ(p.S("typ"), ns) + " " + p.S("name") + (p.T("standard") is { } d ? " = " + d : "")))})";
        var formen = string.Concat(fns.Select(x => Doku(x.F.T("doku")) + $"public interface {Faehigkeit(x.F)} : {(x.Liest ? "IReadStore" : "IWriteStore")} {{ {Kopf(x.F, x.Liest, ns)}; }}\n\n"));
        Datei(ns, name, formen + Doku(s.T("doku")) + $"public interface {name} : {string.Join(", ", new[] { "IStore" }.Concat(fns.Select(x => Faehigkeit(x.F))))} {{ }}\n");
        foreach (var x in fns) faehigkeiten[x.F.S("_id")] = ($"global::{ns}.{Faehigkeit(x.F)}", Faehigkeit(x.F));

        var klasse = s.L("klassen").Select(k => int.Parse(k.ToString())).DefaultIfEmpty(1).First();
        if (!Storebasis.TryGetValue(klasse, out var basis)) { _unbekannt.Add($"Store {name}: die Klasse {klasse} gibt es nicht"); return; }
        // Eine neue Generation leert, was der Store schreibt: die Read-Models an ihm und die, die seine Schreib-Fähigkeiten nehmen.
        var dokumente = klasse != 1 ? [] : _m.L("readModels").Where(r => r.S("store") == name || r.S("amStore") == name || s.L("writeFns").Any(f => f.L("params").Any(p => Kurz(p.S("typ")) == r.S("name")))).Select(r => $"typeof({Voll(r.S("name"))})");
        // Ein neuer Store nennt seine Umsetzung noch nicht: Sie heißt wie er, ohne das I.
        var (ort, umsetzung) = impl.S("name") != "" ? (impl.S("namespace"), impl.S("name")) : (Stores + ns[Lesen.Length..], Regex.Replace(name, "^I(?=\\p{Lu})", ""));
        Datei(ort, umsetzung, Doku(impl.T("doku")) + $"public sealed class {umsetzung}({basis.Nimmt}) : {basis.Basis}({string.Join(", ", new[] { string.Format(basis.Gibt, umsetzung) }.Concat(dokumente))}), global::{ns}.{name}\n{{\n"
            + string.Join('\n', fns.Select(x => { var r = Code(x.F, $"Store {name}: {x.F.S("name")}"); return Rumpf($"store:{name}/{x.F.S("name")}", $"public {(r.Contains("await ") ? "async " : "")}{Kopf(x.F, x.Liest, ort)}", r); })) + "}\n");
    }

    private IReadOnlyDictionary<string, string[]> Akteure()
    {
        var da = _records.Values.Where(r => HatNachrichten(r) && Arten.ContainsKey(r.S("kind")) && (r.S("kind") != "command" || r.S("aggregat") != "" || _genommen.Contains(r.S("name"))))
            .Select(r => r.S("name")).ToHashSet();
        var aus = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        var texte = new List<string>();
        foreach (var a in _m.L("akteure").GroupBy(a => a.S("name")).Select(g => g.Last()))
        {
            var (n, z) = (a.S("name"), new List<string>());
            foreach (var (marke, liste) in new[] { ("IDarf", "darf"), ("IHoert", "hoert") })
                foreach (var t in a.Namen(liste))
                    if (da.Contains(t)) z.Add($"{marke}<{t}>"); else _unbekannt.Add($"{n}: {t}");
            aus[n] = a.Namen("darf").Where(t => da.Contains(t) && _records.TryGetValue(t, out var r) && r.S("kind") is "command" or "query").Order(StringComparer.Ordinal).ToArray();
            texte.Add(Doku(a.T("doku")) + $"public sealed record {n} : IAkteur" + string.Concat(z.Select(x => ",\n    " + x)) + ";\n");
        }
        var usings = _m.L("aggregate").Concat(_records.Values).Select(a => a.S("namespace")).Where(n => n.StartsWith("Domain.") || IstKatalog(n)).Distinct().Order(StringComparer.Ordinal);
        _dateien["Domain.Akteure/Akteure.cs"] = Kopf + "using Abstractions;\n" + string.Concat(usings.Select(u => $"using {u};\n")) + "\nnamespace Domain.Akteure;\n\n" + string.Join('\n', texte);
        return aus;
    }
}
