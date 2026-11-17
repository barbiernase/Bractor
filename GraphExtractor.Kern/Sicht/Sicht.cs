using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GraphExtractor;

/// <summary>Eine Karte des Editors: Id (= Knoten-Id im Editor, z. B. <c>rec:X</c>, <c>dec:decide:A/C</c>), Art, Name, die Board-Daten und
/// ggf. ihr Besitzer (Handle → Projektion/Reader, Fn → Store).</summary>
public sealed record SichtKarte(string Id, string Art, string Name, JsonObject Ref, SichtKarte? Besitzer = null);

/// <summary>
/// Die ABLEITUNGEN des Boards (Werkbank P7.3, CLAUDE.md W3): alles, was der Editor früher aus dem Board nachrechnete —
/// Karten und Kanten, Domäne, Block (Aggregat), Akteur-Mengen und Akteur-Rahmen, Store-Scope, Inseln, eingeklappte Details, die statische
/// Kette einer Karte, die Anschlussleiste der Clients und „was passt an diesen Port“ (⊕). Gerechnet wird NUR hier;
/// der Editor zeichnet, was ankommt (<c>board.sicht</c>, <c>/api/werkbank/kette</c>, <c>/api/werkbank/passt</c>).
/// <para>Eingabe ist das Board selbst (Code-Stand). Die Regeln sind die des früheren Editor-JS (dieselben Karten-Ids, dieselbe Reihenfolge der
/// Kanten — die Zuordnung von Datentypen folgt ihren Nachbarn in Kanten-Reihenfolge). Ansichts-Wünsche (Heimat neuer Karten, gewünschte
/// Akteur-Reihenfolge, ausgeblendete Arten) bleiben Sache der Ansicht; Code-Blöcke (📝/🤖) gibt es erst im Editor — sie folgen ihrem Besitzer.</para>
/// </summary>
public sealed partial class Sicht
{
    public const string Geteilt = "§geteilt";
    public const string AkteurBlock = "§akteure";
    public const string OhneAkteur = "§ohneAkteur";
    public const string ClientPraefix = "§client:";

    private readonly JsonObject _board;
    private readonly List<JsonObject> _records, _enums, _aggregate, _decider, _applier, _states,
        _akteure, _clients, _apps, _readModels, _stores, _projektionen, _reader, _codeKarten, _bausteinFunktionen, _graphen, _uebersetzungen, _ohneEingang;
    private readonly Dictionary<string, (HashSet<string> Direkt, HashSet<string> Kette)> _mengen = new(StringComparer.Ordinal);

    public IReadOnlyList<SichtKarte> Karten { get; }
    public IReadOnlyDictionary<string, SichtKarte> KarteVon { get; }
    public IReadOnlyList<(string Von, string Nach)> Kanten { get; }
    private readonly Dictionary<string, List<string>> _aus = new(StringComparer.Ordinal), _ein = new(StringComparer.Ordinal);

    private Sicht(JsonObject board)
    {
        _board = board;
        List<JsonObject> Liste(string k) => Alle(board[k]).ToList();
        _records = Liste("records"); _enums = Liste("enums"); _aggregate = Liste("aggregate"); _decider = Liste("decider");
        _applier = Liste("applier");
        _akteure = Liste("akteure"); _clients = Liste("clients"); _apps = Liste("apps"); _readModels = Liste("readModels"); _stores = Liste("stores");
        _projektionen = Liste("projektionen"); _reader = Liste("reader"); _codeKarten = Liste("codeKarten");
        _bausteinFunktionen = Liste("bausteinFunktionen"); _graphen = Liste("graphen"); _uebersetzungen = Liste("uebersetzungen");
        _ohneEingang = Liste("ohneEingang");
        // Wie der Editor das Board liest: je Aggregat mit State eine State-Karte.
        _states = _aggregate.Where(a => Alle(a["state"]).Any()).Select(a => new JsonObject { ["_id"] = "state:" + S(a, "name"), ["aggregat"] = S(a, "name") }).ToList();
        foreach (var (n, m) in Eintraege(board["rahmen"]?["akteurMengen"] as JsonObject))
            _mengen[n] = (Strings(m?["direkt"]).ToHashSet(StringComparer.Ordinal), Strings(m?["kette"]).ToHashSet(StringComparer.Ordinal));

        Karten = BaueKarten();
        var von = new Dictionary<string, SichtKarte>(StringComparer.Ordinal);
        foreach (var k in Karten) von[k.Id] = k;   // wie im Editor: die letzte Karte einer Id gilt
        KarteVon = von;
        Kanten = BaueKanten();
        foreach (var (a, b) in Kanten)
        {
            if (a == b || !von.ContainsKey(a) || !von.ContainsKey(b)) continue;
            Dazu(_aus, a, b);
            Dazu(_ein, b, a);
        }
        static void Dazu(Dictionary<string, List<string>> m, string k, string v)
        {
            if (!m.TryGetValue(k, out var l)) m[k] = l = [];
            if (!l.Contains(v)) l.Add(v);
        }
    }

    public static Sicht Aus(JsonObject board) => new(board);

    // ── JSON-Zugriff (JS-Wahrheitswerte: "" und fehlend sind falsch) ──
    internal static IEnumerable<JsonObject> Alle(JsonNode? n) => (n as JsonArray)?.OfType<JsonObject>() ?? [];
    internal static IEnumerable<KeyValuePair<string, JsonNode?>> Eintraege(JsonObject? o) => o ?? [];
    internal static string S(JsonNode? o, string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    internal static bool B(JsonNode? o, string k) => o?[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    internal static IEnumerable<string> Strings(JsonNode? n) =>
        (n as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "") ?? [];
    internal static IEnumerable<string> L(JsonNode? o, string k) => Strings(o?[k]);
    /// <summary>Wahrheitswert wie in JS: fehlend, <c>null</c>, <c>false</c>, <c>0</c> und <c>""</c> sind falsch.</summary>
    internal static bool Wahr(JsonNode? n) => n switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        _ => true,
    };

    private Dictionary<string, JsonObject>? _recVon;
    private JsonObject? RecByName(string? n)
    {
        if (string.IsNullOrEmpty(n)) return null;
        if (_recVon == null)
        {
            _recVon = new(StringComparer.Ordinal);
            foreach (var r in _records) _recVon.TryAdd(S(r, "name"), r);   // wie find(): der erste Record eines Namens
        }
        return _recVon.GetValueOrDefault(n);
    }
    private bool IstRec(string? n) => RecByName(n) != null;

    // ── Karten (in der Reihenfolge des Editors) ──
    internal static string ClientAnzeige(JsonObject c)
    {
        var n = S(c, "name");
        return n.Length > 1 && n[0] == 'I' && n[1].ToString() != n[1].ToString().ToLowerInvariant() ? n[1..] : n;
    }
    internal static string HandleDisc(JsonObject hd) =>
        new[] { S(hd, "query"), S(hd, "event") }.FirstOrDefault(x => x.Length > 0) ?? "";
    /// <summary>Die Events, die ein Auf einer Projektion hört: das Event selbst bzw. die Events seines Bündels (docs/04 §4.3.1).</summary>
    internal static List<string> HandleEvents(JsonObject hd) =>
        hd["buendel"] is JsonObject b ? L(b, "events").ToList() : S(hd, "event") is { Length: > 0 } e ? [e] : [];
    private static readonly (string Art, string Sammlung, string Praefix)[] HandleArten =
        [("projektion", "projektionen", "prj"), ("reader", "reader", "rdr")];
    internal static List<string> HandleIds(JsonObject o, string oid)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Alle(o["handles"]).Select((hd, hi) =>
        {
            var d = HandleDisc(hd);
            var id = "hd:" + oid + ":" + (d.Length > 0 ? d : "#" + hi);
            if (seen.Contains(id)) id += "#" + hi;
            seen.Add(id);
            return id;
        }).ToList();
    }
    private List<JsonObject> SammlungVon(string sammlung) => sammlung switch
    {
        "projektionen" => _projektionen, "reader" => _reader, _ => [],
    };

    private List<SichtKarte> BaueKarten()
    {
        var k = new List<SichtKarte>();
        foreach (var a in _akteure) k.Add(new("akt:" + S(a, "_id"), "akteur", S(a, "name"), a));
        foreach (var c in _clients) k.Add(new("cl:" + S(c, "_id"), "client", ClientAnzeige(c), c));
        // Apps (docs/10 E18): eine Karte je App — sie setzt einen Client um, ihre Parameter sind Quellen.
        foreach (var a in _apps) k.Add(new("ap:" + S(a, "_id"), "app", S(a, "name"), a));
        foreach (var r in _records) k.Add(new("rec:" + S(r, "name"), S(r, "kind"), S(r, "name"), r));
        foreach (var a in _aggregate) k.Add(new("agg:" + S(a, "name"), "aggregate", S(a, "name"), a));
        foreach (var s in _states) k.Add(new("st:" + S(s, "_id"), "state", S(s, "aggregat") is { Length: > 0 } x ? x : "frei", s));
        foreach (var d in _decider) k.Add(new("dec:" + S(d, "_id"), "decider", S(d, "command"), d));
        foreach (var a in _applier) k.Add(new("app:" + S(a, "_id"), "applier", S(a, "event"), a));
        foreach (var e in _enums) k.Add(new("enum:" + S(e, "name"), "enum", S(e, "name"), e));
        // Funktionen: eine Karte je Funktion — mit Eingängen oder gerufen (Methoden statt Auf).
        foreach (var f in _bausteinFunktionen) k.Add(new("fb:" + S(f, "_id"), "bausteinfunktion", S(f, "name"), f));
        // Funktionen ohne Eingang (docs/04 §4.7): eine Karte je Funktion ohne Eingang der Anwendung — die des Frameworks (Core/Katalog) sind nur gelesen und haben keine.
        foreach (var q in _ohneEingang.Where(q => !B(q, "framework"))) k.Add(new("oe:" + S(q, "_id"), "ohneEingang", S(q, "name"), q));
        // Graphen (docs/04 §4.4): eine Karte je Graph-Record — seine Knoten sind Funktionen oder Graphen.
        foreach (var g in _graphen) k.Add(new("gr:" + S(g, "_id"), "graph", S(g, "name"), g));
        // Übersetzungen (docs/04 §4.4): eine Karte je Record der Domäne — sie nimmt TEin und erzeugt TAus.
        foreach (var u in _uebersetzungen) k.Add(new("ue:" + S(u, "_id"), "uebersetzung", S(u, "name"), u));
        foreach (var rm in _readModels) k.Add(new("rm:" + S(rm, "_id"), "readmodel", S(rm, "name"), rm));
        foreach (var s in _stores) k.Add(new("sto:" + S(s, "_id"), "store", S(s, "name"), s));
        foreach (var p in _projektionen) k.Add(new("prj:" + S(p, "_id"), "projektion", S(p, "name"), p));
        foreach (var r in _reader) k.Add(new("rdr:" + S(r, "_id"), "reader", S(r, "name"), r));
        foreach (var c in _codeKarten) k.Add(new(S(c, "_id"), "code", S(c, "name"), c));
        foreach (var (art, sammlung, pre) in HandleArten)
            foreach (var o in SammlungVon(sammlung))
            {
                var oid = pre + ":" + S(o, "_id");
                var ids = HandleIds(o, oid);
                var own = new SichtKarte(oid, art, S(o, "name"), o);
                foreach (var (hd, hi) in Alle(o["handles"]).Select((h, i) => (h, i)))
                    k.Add(new(ids[hi], "handle", HandleDisc(hd) is { Length: > 0 } d ? d : "(neu)", hd, own));
            }
        foreach (var st in _stores)
        {
            var own = new SichtKarte("sto:" + S(st, "_id"), "store", S(st, "name"), st);
            foreach (var f in Alle(st["writeFns"]).Concat(Alle(st["readFns"])))
                k.Add(new("fn:" + S(f, "_id"), "fn", S(f, "name") is { Length: > 0 } n ? n : "?", f, own));
        }
        return k;
    }

    // ── Hilfen über das Board ──
    private Dictionary<string, (JsonObject Store, JsonObject Fn, bool Lesen)>? _fnVon;
    internal (JsonObject Store, JsonObject Fn, bool Lesen)? FnById(string id)
    {
        if (_fnVon == null)
        {
            _fnVon = new(StringComparer.Ordinal);
            foreach (var st in _stores)
            {
                foreach (var w in Alle(st["writeFns"])) _fnVon.TryAdd(S(w, "_id"), (st, w, false));
                foreach (var r in Alle(st["readFns"])) _fnVon.TryAdd(S(r, "_id"), (st, r, true));
            }
        }
        return _fnVon.TryGetValue(id, out var x) ? x : null;
    }
    private string FaehigkeitVorschlag(JsonObject st, JsonObject fn)
    {
        var belegt = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in _stores)
            foreach (var f in Alle(s["writeFns"]).Concat(Alle(s["readFns"])))
                if (!ReferenceEquals(f, fn) && S(f, "faehigkeit").Length > 0) belegt.Add(S(f, "faehigkeit"));
        var n = S(fn, "name");
        var kern = n.Length > 5 && n.EndsWith("Async", StringComparison.Ordinal) ? n[..^5] : n;
        static string OhneI(string x) => Regex.IsMatch(x, "^I[A-Z]") ? x[1..] : x;
        var v = "I" + kern;
        if (belegt.Contains(v)) v = "I" + kern + OhneI(S(st, "name"));
        return v;
    }
    /// <summary>Die gerufene Funktion zu einem Konstruktor-Parametertyp (einfacher Name, ohne <c>?</c>) — oder null (Konfig-Record, Logger …).</summary>
    internal JsonObject? GerufenZu(string typ)
    {
        var t = typ.Trim().TrimEnd('?');
        return _bausteinFunktionen.FirstOrDefault(f => S(f, "name") == t && IstGerufen(f));
    }
    /// <summary>Ist die Funktion gerufen (Methoden, kein Eingang)?</summary>
    internal static bool IstGerufen(JsonObject f) => Alle(f["methoden"]).Any() && !Alle(f["eingaenge"]).Any();
    /// <summary>Die Funktion dieses Namens — oder null.</summary>
    internal JsonObject? BausteinFunktion(string name) => _bausteinFunktionen.FirstOrDefault(x => S(x, "name") == name);
    /// <summary>Die Funktion ohne Eingang dieses Namens (auch eine des Frameworks) — oder null.</summary>
    internal JsonObject? OhneEingangNamens(string name) => _ohneEingang.FirstOrDefault(q => S(q, "name") == name);
    /// <summary>Die Karte einer Funktion ohne Eingang (nur die der Anwendung haben eine) — oder null.</summary>
    internal string? OhneEingangKarte(JsonObject q) => B(q, "framework") ? null : "oe:" + S(q, "_id");
    /// <summary>Die Funktionen ohne Eingang, die <paramref name="meldung"/> melden (aus der Signatur von <c>Auf</c>).</summary>
    internal IEnumerable<JsonObject> Meldende(string meldung) => _ohneEingang.Where(q => L(q, "meldet").Contains(meldung));
    /// <summary>Was eine Funktion ohne Eingang meldet (einfache Namen).</summary>
    internal static IEnumerable<string> Meldet(JsonObject q) => L(q, "meldet");
    /// <summary>Die Übersetzungen, deren Quelle eine Meldung ist (was eine Funktion ohne Eingang meldet, docs/04 §4.7).</summary>
    internal IEnumerable<JsonObject> MeldungsUebersetzungen => _uebersetzungen.Where(u => Sorte(S(u, "ein")) == "meldung");
    /// <summary>
    /// Für welche Akteure eine Funktion ohne Eingang hineingeben kann: eine Übersetzung macht aus einer ihrer Meldungen eine Nachricht, die der Akteur darf
    /// (aus den Typen, kein Marker) — je Akteur die Übersetzungen. Welcher es in einer Instanz ist, sagt ihr Token.
    /// </summary>
    internal IEnumerable<(JsonObject Akteur, List<JsonObject> Uebersetzungen)> HineinFuer(JsonObject q)
    {
        var meldet = Meldet(q).ToHashSet(StringComparer.Ordinal);
        var us = MeldungsUebersetzungen.Where(u => meldet.Contains(Basis(S(u, "ein")))).ToList();
        foreach (var a in _akteure)
            if (us.Where(u => L(a, "darf").Contains(Basis(S(u, "aus")))).ToList() is { Count: > 0 } passend) yield return (a, passend);
    }

    /// <summary>Die Konstruktor-Parameter einer Funktion: der Klasse, bzw. aller Umsetzungen einer Schnittstelle.</summary>
    internal static IEnumerable<JsonObject> BausteinKonstruktor(JsonObject f) =>
        Alle(f["konstruktor"]).Concat(Alle(f["umsetzungen"]).SelectMany(u => Alle(u["konstruktor"])));
    /// <summary>Die Funktionen, deren Klasse oder Umsetzung die gerufene Funktion im Konstruktor nimmt.</summary>
    internal IEnumerable<JsonObject> GerufenNutzer(JsonObject g) =>
        _bausteinFunktionen.Where(f => !ReferenceEquals(f, g) && BausteinKonstruktor(f).Any(p => ReferenceEquals(GerufenZu(S(p, "typ")), g)));
    /// <summary>Die Funktionen ohne Eingang der Anwendung, deren Konstruktor die Technik nimmt.</summary>
    internal IEnumerable<JsonObject> OhneEingangNutzer(JsonObject g) =>
        _ohneEingang.Where(q => !B(q, "framework") && Alle(q["konstruktor"]).Any(p => ReferenceEquals(GerufenZu(S(p, "typ")), g)));
    private (JsonObject Store, JsonObject Fn)? LeseFnZu(string typ)
    {
        foreach (var st in _stores)
            foreach (var fn in Alle(st["readFns"]))
            {
                var f = S(fn, "faehigkeit") is { Length: > 0 } x ? x : fn["sig"] != null ? null : FaehigkeitVorschlag(st, fn);
                if (f == typ) return (st, fn);
            }
        return null;
    }
    private static readonly Regex EntwurfSammlung = new(@"^(?:List|IReadOnlyList|IEnumerable)<(.+)>\??$|^(.+)\[\]\??$");
    private Dictionary<string, string>? _elem;
    internal IEnumerable<(string Owner, JsonObject F)> AlleFelder()
    {
        foreach (var r in _records) foreach (var f in Alle(r["felder"])) yield return (S(r, "name"), f);
        foreach (var a in _aggregate) foreach (var f in Alle(a["state"])) yield return (S(a, "name"), f);
        foreach (var rm in _readModels) foreach (var f in Alle(rm["felder"])) yield return (S(rm, "name"), f);
    }
    private static string ElementVon(JsonObject? f)
    {
        if (f == null) return "";
        if (S(f, "elementTyp").Length > 0) return S(f, "elementTyp");
        var m = EntwurfSammlung.Match(S(f, "typ").Trim());
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim() : "";
    }
    internal string ElementVonTyp(string ty)
    {
        if (_elem == null)
        {
            _elem = new(StringComparer.Ordinal);
            foreach (var (_, f) in AlleFelder())
                if (S(f, "elementTyp").Length > 0) _elem.TryAdd(S(f, "typ"), S(f, "elementTyp"));
        }
        return _elem.GetValueOrDefault(ty) ?? ElementVon(new JsonObject { ["typ"] = ty });
    }
    internal string InnerTyp(string? ty)
    {
        var e = ElementVonTyp(ty ?? "");
        var t = (e.Length > 0 ? e : ty ?? "").Trim();
        if (t.EndsWith('?')) t = t[..^1];
        return t.Trim();
    }
    // ── Kanten (Knoten-Id → Knoten-Id), in der Reihenfolge des Editors; Code-Blöcke (📝/🤖) gibt es hier nicht ──
    private List<(string, string)> BaueKanten()
    {
        var e = new List<(string, string)>();
        void P(string? a, string? b) { if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)) e.Add((a, b)); }
        static string Rec(string n) => "rec:" + n;
        foreach (var a in _akteure)
            foreach (var nm in L(a, "darf"))
            {
                if (IstRec(nm)) P("akt:" + S(a, "_id"), Rec(nm));
                else if (BausteinFunktion(nm) is { } fb) P("akt:" + S(a, "_id"), "fb:" + S(fb, "_id"));
            }
        // Was ein Akteur hört (IHoert): ein Event, ein Hinweis — die Nachricht kommt zu ihm.
        foreach (var a in _akteure)
            foreach (var nm in L(a, "hoert"))
                if (IstRec(nm)) P(Rec(nm), "akt:" + S(a, "_id"));
        // Ein Graph nennt seine Knoten (Funktionen, generische mit Typargument, und Graphen im Graphen).
        foreach (var g in _graphen)
            foreach (var kn in Alle(g["knoten"]))
            {
                var typ = S(kn, "typ");
                var basis = typ.Contains('<') ? typ[..typ.IndexOf('<')] : typ;
                if (BausteinFunktion(basis) is { } fb) P("gr:" + S(g, "_id"), "fb:" + S(fb, "_id"));
                else if (_graphen.FirstOrDefault(x => S(x, "name") == basis) is { } inner) P("gr:" + S(g, "_id"), "gr:" + S(inner, "_id"));
            }
        // Eine Funktion ohne Eingang meldet ihre Meldungen und nimmt Technik im Konstruktor (wie eine Funktion).
        foreach (var q in _ohneEingang.Where(q => !B(q, "framework")))
        {
            var qid = "oe:" + S(q, "_id");
            foreach (var m in Meldet(q)) if (IstRec(m)) P(qid, Rec(m));
            foreach (var p in Alle(q["konstruktor"])) if (GerufenZu(S(p, "typ")) is { } g) P(qid, "fb:" + S(g, "_id"));
        }
        // Eine Übersetzung nimmt TEin und erzeugt TAus.
        foreach (var u in _uebersetzungen)
        {
            if (IstRec(Basis(S(u, "ein")))) P(Rec(Basis(S(u, "ein"))), "ue:" + S(u, "_id"));
            if (IstRec(Basis(S(u, "aus")))) P("ue:" + S(u, "_id"), Rec(Basis(S(u, "aus"))));
        }
        foreach (var d in _decider)
        {
            var did = "dec:" + S(d, "_id");
            if (IstRec(S(d, "command"))) P(Rec(S(d, "command")), did);
            if (S(d, "aggregat").Length > 0) P(did, "agg:" + S(d, "aggregat"));
            foreach (var o in Alle(d["ergibt"])) if (IstRec(S(o, "event"))) P(did, Rec(S(o, "event")));
        }
        foreach (var a in _applier)
        {
            var aid = "app:" + S(a, "_id");
            if (IstRec(S(a, "event"))) P(Rec(S(a, "event")), aid);
            if (S(a, "aggregat").Length > 0) P(aid, "agg:" + S(a, "aggregat"));
        }
        foreach (var s in _states) if (S(s, "aggregat").Length > 0) P("st:" + S(s, "_id"), "agg:" + S(s, "aggregat"));
        // Direkte Abfrage (docs/03 §3.2): Query → Aggregat → Antworten (die Frage im Decider).
        foreach (var a in _aggregate)
            foreach (var f in Alle(a["fragen"]))
            {
                if (IstRec(S(f, "query"))) P(Rec(S(f, "query")), "agg:" + S(a, "name"));
                foreach (var x in L(f, "antworten")) if (IstRec(x)) P("agg:" + S(a, "name"), Rec(x));
            }
        // Funktionen (docs/10 §10.3): Eingang → Funktion → Ausgaben, Lese-Fähigkeit, gerufene Funktion im Konstruktor (der Klasse bzw. einer
        //   Umsetzung — auch die Umsetzung einer gerufenen kann eine andere nehmen).
        foreach (var f in _bausteinFunktionen)
        {
            var fid = "fb:" + S(f, "_id");
            foreach (var ein in Alle(f["eingaenge"]))
            {
                if (IstRec(S(ein, "eingang"))) P(Rec(S(ein, "eingang")), fid);
                foreach (var a in L(ein, "ausgaben")) if (IstRec(a)) P(fid, Rec(a));
                foreach (var p in Alle(ein["faehigkeiten"])) if (LeseFnZu(S(p, "typ")) is { } z) P(fid, "fn:" + S(z.Fn, "_id"));
            }
            foreach (var p in BausteinKonstruktor(f))
                if (GerufenZu(S(p, "typ")) is { } g && !ReferenceEquals(g, f)) P(fid, "fb:" + S(g, "_id"));
        }
        foreach (var rm in _readModels)
            if (_stores.FirstOrDefault(s => S(s, "name") == S(rm, "store")) is { } st) P("rm:" + S(rm, "_id"), "sto:" + S(st, "_id"));
        foreach (var st in _stores)
            foreach (var fn in Alle(st["writeFns"]).Concat(Alle(st["readFns"]))) P("fn:" + S(fn, "_id"), "sto:" + S(st, "_id"));
        // Handles: Hub-Kante Handle → Besitzer; Eingang → Handle → Ausgänge.
        var hid = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
        foreach (var (_, sammlung, pre) in HandleArten)
            foreach (var o in SammlungVon(sammlung))
            {
                var ids = HandleIds(o, pre + ":" + S(o, "_id"));
                foreach (var (hd, hi) in Alle(o["handles"]).Select((h, i) => (h, i))) hid[hd] = ids[hi];
            }
        foreach (var p in _projektionen)
            foreach (var hd in Alle(p["handles"]))
            {
                var h = hid[hd];
                P(h, "prj:" + S(p, "_id"));
                foreach (var ev in HandleEvents(hd)) if (IstRec(ev)) P(Rec(ev), h);
                foreach (var fid in L(hd, "fns")) if (FnById(fid) != null) P(h, "fn:" + fid);
            }
        foreach (var r in _reader)
        {
            // Die Projektionen hinter dem Reader: aus seinen Lese-Fähigkeiten (wer in denselben Store schreibt) — der Server leitet ab.
            foreach (var p in _projektionen.Where(x => L(r, "projektionen").Contains(S(x, "name")))) P("rdr:" + S(r, "_id"), "prj:" + S(p, "_id"));
            foreach (var hd in Alle(r["handles"]))
            {
                var h = hid[hd];
                P(h, "rdr:" + S(r, "_id"));
                if (IstRec(S(hd, "query"))) P(Rec(S(hd, "query")), h);
                foreach (var fid in L(hd, "fns")) if (FnById(fid) != null) P(h, "fn:" + fid);
                foreach (var resp in L(hd, "responses")) if (IstRec(resp)) P(h, Rec(resp));
            }
        }
        // Store-API: Records in Fn-Parametern/-Rückgaben gehören an ihre Fn.
        foreach (var st in _stores)
            foreach (var fn in Alle(st["writeFns"]).Concat(Alle(st["readFns"])))
                foreach (var t in new[] { S(fn, "rueckgabe") }.Concat(Alle(fn["params"]).Select(x => S(x, "typ"))))
                    foreach (Match m in Regex.Matches(t, @"[A-Za-z_]\w*"))
                        if (RecByName(m.Value) is { } r && S(r, "kind") != "command") P(Rec(m.Value), "fn:" + S(fn, "_id"));
        // Typ-Komposition: VO/Enum → Feld-Owner (Record/Aggregat/ReadModel).
        var vo = _records.Where(r => S(r, "kind") == "valueobject").Select(r => S(r, "name")).ToHashSet(StringComparer.Ordinal);
        var en = _enums.Select(x => S(x, "name")).ToHashSet(StringComparer.Ordinal);
        string? OwnerId(string o) =>
            _records.Any(r => S(r, "name") == o) ? "rec:" + o
            : _aggregate.Any(a => S(a, "name") == o) ? "agg:" + o
            : _readModels.FirstOrDefault(rm => S(rm, "name") == o) is { } rm ? "rm:" + S(rm, "_id")
            : _states.Any(s => S(s, "_id") == o) ? "st:" + o : null;
        foreach (var (owner, f) in AlleFelder())
        {
            var bt = InnerTyp(S(f, "typ"));
            if (OwnerId(owner) is not { } oid) continue;
            if (vo.Contains(bt)) P("rec:" + bt, oid);
            else if (en.Contains(bt)) P("enum:" + bt, oid);
        }
        return e;
    }

    internal IReadOnlyList<string> Aus(string id) => _aus.GetValueOrDefault(id) ?? (IReadOnlyList<string>)[];
    internal IReadOnlyList<string> Ein(string id) => _ein.GetValueOrDefault(id) ?? (IReadOnlyList<string>)[];

    /// <summary>Sortierung wie <c>localeCompare</c> im Browser (ICU, nicht ordinal).</summary>
    internal static int Locale(string a, string b) => string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.None);
}
