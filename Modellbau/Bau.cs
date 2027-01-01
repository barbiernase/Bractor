using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Modellbau;

/// <param name="Karte">Die Karte im Editor; null, wenn der Fehler in Bractors eigenem Code liegt (<paramref name="Ort"/>).</param>
public sealed record Fehler(string? Karte, string? Ort, int Zeile, string Code, string Text);

/// <param name="Stand">Der gebaute Stand (auch bei einem Fehler der letzte gute); null, wenn noch nie einer baute.</param>
/// <param name="Geaendert">Die Karten, deren Code sich gegenüber dem letzten guten Stand geändert hat (weggefallene mit <c>−</c> davor).</param>
public sealed record Ergebnis(bool Ok, bool Neu, double Sekunden, string? Stand, IReadOnlyList<string> Geaendert, IReadOnlyList<string> Unbekannt, IReadOnlyList<Fehler> Fehler);

/// <summary>
/// Vom Modell zum gebauten Stand. Eine BAUKOPIE der Solution (Stand ihres HEAD) trägt den alten Stand; geschrieben werden nur die Dateien, die sich unterscheiden, und <c>dotnet build</c>
/// baut nur, was daran hängt — mit den Analyzern und Generatoren der Solution (Stufe 2). Baut es, wird das Ergebnis als <c>staende/&lt;hash&gt;</c> abgelegt: ein Testlauf läuft aus seinem
/// Stand, auch wenn darüber schon weitergebaut wird. Die Solution selbst wird nur gelesen.
/// </summary>
public sealed partial class Bau(string solution, string ablage)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int BehalteStaende = 5, BehalteFassungen = 200;
    private string Kopie => Path.Combine(ablage, "bau");
    private string Staende => Path.Combine(ablage, "staende");
    private string ModellDatei => Path.Combine(ablage, "modell.json");
    private readonly SemaphoreSlim _einer = new(1);

    [GeneratedRegex(@"^\s*(.+?)\((\d+),(\d+)\): error (\w+): (.+?)(?: \[[^\]]*\])?$", RegexOptions.Multiline)] private static partial Regex Meldung();
    [GeneratedRegex(@"(decide|apply|uebersetzung|vorgang|funktion|umsetzung|graph|projektion|reader|store)@([^@/\\]+)(?:@([^@/\\]+))?$")] private static partial Regex MarkeAmEnde();
    [GeneratedRegex(@"^(Commands|Events|Queries|Responses|ValueObjects|Enums|Konfigs|Graphen|Meldungen)\.cs$")] private static partial Regex Nachrichtendatei();

    /// <summary>Die Id einer Karte als Dateiname für <c>#line</c>; ein Doppelpunkt darin verwirrte die Fehlerausgabe von MSBuild.</summary>
    public static string Marke(string karte) => karte.Replace(':', '@').Replace('/', '@');

    // ── Der Stand ──

    /// <summary>Das zuletzt geschickte Modell, unverändert — auch wenn es nicht baut.</summary>
    public string? Modell => File.Exists(ModellDatei) ? File.ReadAllText(ModellDatei) : null;
    public string? AktuellerStand => Text(Path.Combine(ablage, "stand"));
    public string Host(string stand) => Path.Combine(Staende, stand, "host", "Host.Grpc.dll");
    public IReadOnlyDictionary<string, string[]> Akteure(string stand) => JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(Path.Combine(Staende, stand, "akteure.json")))!;

    /// <summary>Die Queries dieses Stands: Sie gehen an einen Reader oder ein Aggregat, nicht an ein Decide.</summary>
    public IReadOnlySet<string> Fragen(string stand) => JsonSerializer.Deserialize<HashSet<string>>(Text(Path.Combine(Staende, stand, "fragen.json")) ?? "[]")!;

    public static string Fassung(string modell) => Hash(modell);

    /// <summary>Was in dieser Umgebung des Modells läuft und womit, wie es dieser Stand sagt.</summary>
    public Laufwerte Laufwerte(string stand, string umgebung) =>
        JsonSerializer.Deserialize<Dictionary<string, Laufwerte>>(Text(Path.Combine(Staende, stand, "umgebungen.json")) ?? "{}")!.GetValueOrDefault(umgebung) ?? new([], []);

    /// <param name="erwartet">Die Fassung, auf der die Änderung aufsetzt; liegt inzwischen eine andere hier, geschieht nichts und es kommt null zurück.</param>
    /// <param name="gebraucht">Stände, aus denen noch Testläufe laufen könnten; sie bleiben liegen.</param>
    public async Task<Ergebnis?> BaueAsync(string modell, string? erwartet, IReadOnlySet<string> gebraucht, CancellationToken ct)
    {
        await _einer.WaitAsync(ct);
        try { return erwartet is not null && Modell is { } da && Fassung(da) != erwartet && da != modell ? null : await BaueEinzelnAsync(modell, gebraucht, ct); }
        finally { _einer.Release(); }
    }

    private async Task<Ergebnis> BaueEinzelnAsync(string modell, IReadOnlySet<string> gebraucht, CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        var m = JsonNode.Parse(modell) ?? throw new InvalidOperationException("Das Modell ist leer.");
        Directory.CreateDirectory(ablage);
        if (Modell is { } bisher && bisher != modell) Schreibe(Path.Combine(ablage, "fassungen", $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json"), bisher);
        foreach (var f in Directory.Exists(Path.Combine(ablage, "fassungen")) ? Directory.GetFiles(Path.Combine(ablage, "fassungen")).OrderDescending(StringComparer.Ordinal).Skip(BehalteFassungen) : []) File.Delete(f);
        Schreibe(ModellDatei, modell);
        var commit = (await LaufeAsync("git", ["-C", solution, "rev-parse", "HEAD"], ablage, ct)).Ausgabe.Trim();
        await KopiereAsync(commit, ct);
        var e = Erzeuger.Erzeuge(m, await WissenAsync(commit, ct));

        // Der Stand ist, was gebaut wird — nicht, was im Modell steht: eine verschobene Karte oder ein Vorgang, den dieser Stand noch nicht erzeugt, ergibt denselben.
        var stand = Hash(commit + "\n" + string.Join('\n', e.Dateien.Select(d => d.Key + "\n" + d.Value)) + JsonSerializer.Serialize(e.Umgebungen, Json));
        var alt = Bloecke(AktuellerStand);
        var neu = e.Bloecke.ToDictionary(b => b.Key, b => Hash(b.Value));
        var geaendert = neu.Where(b => alt.GetValueOrDefault(b.Key) != b.Value).Select(b => b.Key).Concat(alt.Keys.Where(k => !neu.ContainsKey(k)).Select(k => "−" + k)).Order(StringComparer.Ordinal).ToList();
        if (File.Exists(Host(stand)))
        {
            LegeModell(e, commit);                                  // die Baukopie folgt, damit der nächste Unterschied stimmt
            Schreibe(Path.Combine(ablage, "stand"), stand);
            return new(true, false, Zeit(), stand, geaendert, e.Unbekannt, []);
        }

        LegeModell(e, commit);
        var r = await LaufeAsync("dotnet", ["build", "Host.Grpc/Host.Grpc.csproj", "-v", "q", "--nologo", "-clp:NoSummary", "-p:PreferredUILang=de"], Kopie, ct);
        if (r.Code != 0) return new(false, true, Zeit(), AktuellerStand, geaendert, e.Unbekannt, FehlerAus(r.Ausgabe, e.Bloecke.Keys));

        var ziel = Path.Combine(Staende, stand);
        var halb = ziel + ".halb";
        if (Directory.Exists(halb)) Directory.Delete(halb, true);
        KopiereOrdner(Path.Combine(Kopie, "Host.Grpc", "bin", "Debug", "net9.0"), Path.Combine(halb, "host"));
        File.WriteAllText(Path.Combine(halb, "akteure.json"), JsonSerializer.Serialize(e.Akteure, Json));
        File.WriteAllText(Path.Combine(halb, "fragen.json"), JsonSerializer.Serialize(e.Fragen, Json));
        File.WriteAllText(Path.Combine(halb, "umgebungen.json"), JsonSerializer.Serialize(e.Umgebungen, Json));
        File.WriteAllText(Path.Combine(halb, "bloecke.json"), JsonSerializer.Serialize(neu, Json));
        Directory.Move(halb, ziel);
        Schreibe(Path.Combine(ablage, "stand"), stand);
        RaeumeAuf(gebraucht, stand);
        return new(true, true, Zeit(), stand, geaendert, e.Unbekannt, []);
        double Zeit() => Math.Round(uhr.Elapsed.TotalSeconds, 1);
    }

    private Dictionary<string, string> Bloecke(string? stand) =>
        stand is not null && Text(Path.Combine(Staende, stand, "bloecke.json")) is { } t ? JsonSerializer.Deserialize<Dictionary<string, string>>(t)! : new();

    private void RaeumeAuf(IReadOnlySet<string> gebraucht, string aktuell)
    {
        foreach (var d in Directory.GetDirectories(Staende).OrderByDescending(Directory.GetCreationTimeUtc).Skip(BehalteStaende))
            if (Path.GetFileName(d) is var n && n != aktuell && !gebraucht.Contains(n)) Directory.Delete(d, true);
    }

    // ── Die Baukopie ──

    private async Task KopiereAsync(string commit, CancellationToken ct)
    {
        if (Text(Path.Combine(Kopie, ".commit")) == commit) return;
        var frisch = Path.Combine(ablage, "neu");
        if (Directory.Exists(frisch)) Directory.Delete(frisch, true);
        Directory.CreateDirectory(frisch);
        var tar = Path.Combine(ablage, "neu.tar");
        await MussAsync("git", ["-C", solution, "archive", "-o", tar, commit], ct);
        await MussAsync("tar", ["-x", "-f", tar, "-C", frisch], ct);
        File.Delete(tar);
        Directory.CreateDirectory(Kopie);
        var soll = Directory.EnumerateFiles(frisch, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(frisch, f)).ToHashSet();
        foreach (var f in (Text(Path.Combine(Kopie, ".dateien")) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(f => !soll.Contains(f))) File.Delete(Path.Combine(Kopie, f));
        foreach (var f in soll)
        {
            var (von, nach) = (Path.Combine(frisch, f), Path.Combine(Kopie, f));
            if (File.Exists(nach) && File.ReadAllBytes(von).AsSpan().SequenceEqual(File.ReadAllBytes(nach))) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(nach)!);
            File.Copy(von, nach, true);
            File.SetLastWriteTimeUtc(nach, DateTime.UtcNow);          // git archive trägt die Zeit des Commits; dotnet soll sehen, dass sie neu ist
        }
        // Die Artefakte des Codegens (domain.proto, Serialization) sind eingecheckt und eben zurückgesetzt: er muss sie für das Modell neu schreiben.
        var codegen = Path.Combine(Kopie, "Cqrs.Codegen", "bin");
        foreach (var f in Directory.Exists(codegen) ? Directory.GetFiles(codegen, "cqrs-codegen.*.hash", SearchOption.AllDirectories) : []) File.Delete(f);
        File.WriteAllText(Path.Combine(Kopie, ".dateien"), string.Join('\n', soll.Order(StringComparer.Ordinal)));
        File.WriteAllText(Path.Combine(Kopie, ".commit"), commit);
        Directory.Delete(frisch, true);
    }

    /// <summary>Schreibt den Unterschied: neue und geänderte Dateien des Modells; was es nicht mehr gibt, fällt weg bzw. wird wieder Bractors eigenes.</summary>
    private void LegeModell(Erzeugnis e, string commit)
    {
        var liste = Path.Combine(Kopie, ".modell");
        var vorher = (Text(liste) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var aggregate = e.Bloecke.Keys.Where(k => k.StartsWith("decide:")).Select(k => k["decide:".Length..].Split('/')[0]).ToHashSet();
        // Wo das Modell ein Aggregat oder einen Katalog beschreibt, gelten seine Dateien allein; Hilfsklassen, die nur Bractor hat, bleiben. Die Übersetzungen und die Leseseite sind ganz die des Modells.
        string[] ganz = ["Domain.Uebersetzungen", Erzeuger.Lesen, Erzeuger.Stores];
        bool Eigen(string p) => p.StartsWith("Domain/") || ganz.Any(g => p.StartsWith(g + "/")) && p.EndsWith(".cs") || Erzeuger.IstKatalog(p.Split('/')[0]) && p.EndsWith(".cs");
        foreach (var g in ganz) foreach (var f in Directory.EnumerateFiles(Path.Combine(Kopie, g), "*.cs", SearchOption.AllDirectories))
            if (Path.GetRelativePath(Path.Combine(Kopie, g), f).Replace('\\', '/') is var q && !q.StartsWith("obj/") && !q.StartsWith("bin/")) vorher.Add(g + "/" + q);
        foreach (var bereich in e.Dateien.Keys.Where(p => p.StartsWith("Domain/") || Erzeuger.IstKatalog(p.Split('/')[0])).Select(p => Path.GetDirectoryName(p)!).Distinct())
            foreach (var f in Directory.Exists(Path.Combine(Kopie, bereich)) ? Directory.GetFiles(Path.Combine(Kopie, bereich), "*.cs").Select(Path.GetFileName) : [])
                if (Nachrichtendatei().IsMatch(f!) || aggregate.Contains(f!.Split('.')[0])) vorher.Add(bereich.Replace('\\', '/') + "/" + f);
        foreach (var p in vorher.Where(p => !e.Dateien.ContainsKey(p)))
            if (!Eigen(p) && Original(p) is { } o) Schreibe(Path.Combine(Kopie, p), o); else File.Delete(Path.Combine(Kopie, p));
        foreach (var (p, t) in e.Dateien) Schreibe(Path.Combine(Kopie, p), t);
        File.WriteAllText(liste, string.Join('\n', e.Dateien.Keys));
        string? Original(string p) => LaufeAsync("git", ["-C", solution, "show", $"{commit}:{p}"], ablage, default).GetAwaiter().GetResult() is { Code: 0 } r ? r.Ausgabe.TrimStart('﻿') : null;
    }

    private Umgebungswissen? _wissen;
    private string? _wissenVon;

    /// <summary>Was die Solution selbst mitbringt — gelesen aus ihrem Stand, nicht aus der Baukopie (dort steht schon das Modell).</summary>
    private async Task<Umgebungswissen> WissenAsync(string commit, CancellationToken ct)
    {
        if (_wissenVon == commit) return _wissen!;
        async Task<string> Zeige(string p) => (await MussAsync("git", ["-C", solution, "show", $"{commit}:{p}"], ct)).TrimStart('﻿');
        var dateien = (await MussAsync("git", ["-C", solution, "ls-tree", "-r", "--name-only", commit], ct)).Split('\n');
        var (usings, projekte) = (new Dictionary<string, string[]>(), new Dictionary<string, string>());
        foreach (var k in dateien.Where(p => p.EndsWith(".csproj") && (Erzeuger.IstKatalog(p.Split('/')[0]) || p.StartsWith("Domain.Uebersetzungen/"))))
        {
            var name = k.Split('/')[0];
            projekte[name] = await Zeige(k);
            var liste = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var p in dateien.Where(p => p.StartsWith(name + "/") && p.EndsWith(".cs"))) liste.UnionWith(Regex.Matches(await Zeige(p), @"^using ([\w.]+);", RegexOptions.Multiline).Select(x => x.Groups[1].Value));
            usings[name] = [.. liste];
        }
        _wissenVon = commit;
        return _wissen = new(usings, projekte);
    }

    // ── Der Compiler ──

    private IReadOnlyList<Fehler> FehlerAus(string ausgabe, IEnumerable<string> karten)
    {
        // Eine Regel über das Gesamtbild kennt keinen Ort, nennt aber zuerst den Namen des Bausteins.
        string? Karte(string text) => Regex.Match(text, @"^'(\w+)'") is { Success: true } m ? karten.FirstOrDefault(k => k is not null && k[(k.IndexOf(':') + 1)..] == m.Groups[1].Value) : null;
        var l = Meldung().Matches(ausgabe).Select(m =>
        {
            var (ort, zeile, code, text) = (m.Groups[1].Value, int.Parse(m.Groups[2].Value), m.Groups[4].Value, m.Groups[5].Value.Trim());
            if (MarkeAmEnde().Match(ort) is { Success: true } k)
                return new Fehler(k.Groups[1].Value + ":" + k.Groups[2].Value + (k.Groups[3].Success ? "/" + k.Groups[3].Value : ""), null, zeile, code, text);
            return new Fehler(null, ort.StartsWith(Kopie) ? Path.GetRelativePath(Kopie, ort) : ort, zeile, code, text);
        }).Where(f => f.Code != "MSB6006").Distinct().ToList();
        // Ein Analyzer meldet manchmal ohne Ort („CSC : error CQRS…“).
        foreach (var z in ausgabe.Split('\n').Where(z => z.Contains(": error CQRS") && !Meldung().IsMatch(z)))
            if (Regex.Match(z, @"error (CQRS\d+): (.+?)(?: \[[^\]]*\])?\s*$") is { Success: true } c && l.All(f => f.Text != c.Groups[2].Value)) l.Add(new(Karte(c.Groups[2].Value), null, 0, c.Groups[1].Value, c.Groups[2].Value));
        return l.Count > 0 ? l : [new(null, null, 0, "", string.Join('\n', ausgabe.Split('\n').Where(z => z.Contains("error")).DefaultIfEmpty(ausgabe).Take(5)))];
    }

    // ── Werkzeug ──

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
    private static string? Text(string p) => File.Exists(p) ? File.ReadAllText(p) : null;

    /// <summary>Nur, was sich ändert — sonst baute dotnet alles neu.</summary>
    private static void Schreibe(string p, string text)
    {
        if (Text(p) == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static void KopiereOrdner(string von, string nach)
    {
        foreach (var f in Directory.EnumerateFiles(von, "*", SearchOption.AllDirectories))
        {
            var z = Path.Combine(nach, Path.GetRelativePath(von, f));
            Directory.CreateDirectory(Path.GetDirectoryName(z)!);
            File.Copy(f, z);
        }
    }

    private async Task<string> MussAsync(string programm, string[] args, CancellationToken ct) =>
        await LaufeAsync(programm, args, ablage, ct) is { Code: 0 } r ? r.Ausgabe : throw new InvalidOperationException($"{programm} {string.Join(' ', args.Take(4))}: gescheitert");

    private static async Task<(int Code, string Ausgabe)> LaufeAsync(string programm, string[] args, string ordner, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(programm, args) { WorkingDirectory = ordner, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "de";
        using var p = Process.Start(psi)!;
        var (aus, err) = (p.StandardOutput.ReadToEndAsync(ct), p.StandardError.ReadToEndAsync(ct));
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await aus + (p.ExitCode == 0 ? "" : await err));
    }
}
