# Plan: Ohne Quellen — Funktionen laufen als Instanz auf einem Rechner

Stand 2026-11-13, zweite Fassung: Schritt 1 umgesetzt (noch nicht committet). Maßstab für den Umbau; umgesetzt wird Schritt für Schritt, jeder Schritt auf Tobis Wort.
Löst den Begriff „Quelle“ ab, den die Pläne „Clients und Quellen“ und „Rechner und Apps“ eingeführt haben (Git-Verlauf). Nach der Umsetzung steht der
Inhalt in den Kapiteln (docs/04, docs/07, docs/10, docs/11, docs/konzept-akteure.md, CLAUDE.md), und der Plan geht in den Git-Verlauf.

## Worum es geht

Tobis Satz ist der Maßstab:

> Auf **diesem Rechner** läuft die **Instanz einer Funktion** mit **dieser Konfig**. Sie erzeugt eine Nachricht eines Typs. Eine **Übersetzung**
> macht daraus den Command an das **Ziel** — an ein Aggregat oder an den Kopf eines Graphen.

Heute braucht dieser Satz vier Begriffe mehr, als er hat. Der Dateiwächter ist keine Funktion, sondern eine **Quellart** (`IQuellart`) mit eigener
Methode `Lausche`. Er läuft nicht als Instanz, sondern als **Quelle**, also als Parameter einer **App** (`KameraApp([Uebersetzt<…>] Dateiwaechter Kamera)`).
Die App braucht dafür einen eigenen **Client** (`Linienrechner`), der nur dazu da ist. Und seine Übersetzung ist eine eigene Art, die
**Übersetzung der Akteur-Seite**, an einem eigenen Ort (`Domain.Akteure/Uebersetzungen.cs`). Im Editor ergibt das eine Sonderspalte, die Tobi als
„wirr und falsch“ verworfen hat.

Künftig gibt es nur noch, was der Satz nennt: **Funktion, Instanz, Rechner, Konfig, Übersetzung, Ziel.** Den Weg von der Übersetzung zum Ziel gibt es
heute schon: So geht der Ausgang eines Graphen an ein Aggregat. Neu ist nur, dass eine Funktion auch **ohne eingehende Nachricht** rechnen darf und
dann für sich als Instanz läuft.

## Das Modell

Am Beispiel des Kamera-Eingangs.

```csharp
// Core/Katalog/Dateiwaechter.cs — eine Funktion ohne Eingang: sie rechnet von selbst, je fertige Datei eine Nachricht.
public sealed class Dateiwaechter(Dateiwaechterkonfig konfig) : IFunktion
{
    public async IAsyncEnumerable<DateiGefunden> Auf([EnumeratorCancellation] CancellationToken ct) { … }
}

// Abstractions/Katalog.cs — was sie ausgibt: eine Meldung mit einer Kennung aus ihrem Inhalt (kein Command: eine Übersetzung macht einen daraus).
public sealed record DateiGefunden(string Name, string Pfad, …) : IMeldung { string IMeldung.Kennung => …; }

// Domain.Uebersetzungen/Bildvorschau/Uebersetzungen.cs — eine gewöhnliche Übersetzung, am selben Ort wie alle anderen.
public sealed class DateiGefunden_LiesBild_1(DateiGefunden source) : ITranslate<DateiGefunden, LiesBild>
{
    public LiesBild Translate() => new(Name: source.Name, Pfad: source.Pfad, Groesse: source.Groesse, ErkanntAm: source.ErkanntAm);
}
```

```json
// umgebungen/sim-main/funktionen/linie1.json — die Instanz: welche Funktion, auf welchem Rechner, mit welchem Token, mit welchen Werten.
{ "Funktion": "Dateiwaechter", "Rechner": "localhost", "Token": "sim-kamerasystem",
  "Pfad": "${env:HOME}/cqrs-sim/${branch}/DateiErkannt", "Fertig": "Stabil", "Kennung": "PfadGroesseZeit" }
```

Der Weg: Die Instanz `linie1` läuft im Rechnerdienst von `localhost`. Je fertige Datei gibt der Dateiwächter `DateiGefunden` aus. Die Übersetzung macht
daraus `LiesBild`, das nach seinem Typ an den Kopf der Bildaufbereitung geht, und deren Ausgang geht wie heute über `BildGedeutet_NimmBildAuf_1` an das
Bildpaar. Zwei Linien sind zwei Instanz-Dateien. Ein Taktgeber ist ebenso eine Funktion ohne Eingang. Ein Command an ein Aggregat als Ziel der
Übersetzung geht direkt dorthin.

**Was wegfällt:** `IQuellart`; die Methode `Lausche` als eigene Form; die Quellen als Parameter einer App samt `[Uebersetzt<U>]`; die Übersetzung der
Akteur-Seite als eigene Art und ihr Ort `<Wurzel>.Akteure/Uebersetzungen.cs`; die Quellen in der App-Instanz (`Quellen` in `apps/<instanz>.json`); im
Beispiel die `KameraApp` und der Client `Linienrechner`, die es nur für die Quelle gab. Eine App ist danach nur noch Software (Blazor, Python).

**Was bleibt:** der Akteur `KameraSystem : IDarf<LiesBild>` (alles, was hineinkommt, kommt von einem Akteur), der Rechnerdienst als Ort, an dem die
Instanz läuft, die Kennung aus dem Inhalt (genau einmal) und die Übersetzung nach dem Typ.

## Entscheidungen

Als sichere Vorgaben gesetzt; Tobi kann jede zurücknehmen, bevor der Schritt beginnt, der sie braucht.

1. **Eine Funktion ohne Eingang** hat genau ein `Auf(CancellationToken)` ohne Nachricht, das einen Strom ausgibt (`IAsyncEnumerable<T>` bzw.
   `IAsyncEnumerable<OneOf<A, B>>` — mehrere Fälle sind mehrere Ausgänge, wie beim Decide). Eine Funktion hat entweder `Auf` mit Nachricht (sie ist Knoten
   eines Graphen) oder dieses eine `Auf` ohne Nachricht (sie läuft als Instanz) — nie beides; in einem Graphen steht sie nie. Ihr Konstruktor nimmt
   Konfig-Records, Technik und `ILogger<T>`, aber kein `IZustand<T>`: was sie gesehen hat, merkt sie sich selbst, nach einem Neustart meldet sie
   erneut.
2. **Was sie ausgibt, ist eine Meldung mit Kennung** (`IMeldung`, `string Kennung` aus dem Inhalt) — wie bisher **kein Command**: Eine Übersetzung nach
   dem Typ macht immer erst den Command daraus. *Abweichung von der ersten Fassung* (dort `IMeldung : ICommand`): Als Command müsste eine Meldung des
   Frameworks über die Leitung reisen können und fiele unter die Empfänger-Regel (CQRS116); das hätte Leitung und Prüfungen erweitert, ohne dass es der
   Satz braucht. Der Name `IMeldung` bleibt, weil er sagt, was es ist (etwas, das draußen geschah); er ist kein Quellen-Begriff mehr.
3. **Eine Instanz einer Funktion** steht in der Umgebung unter `funktionen/<instanz>.json`: `Funktion`, `Rechner` (Pflicht, aus dem Pool), `Token`
   (Pflicht), die Werte ihres Konfig-Records flach daneben, wahlweise `Technik` und bei einer Annahme `Port`. Eine Funktion darf beliebig viele Instanzen
   haben — sie ist Absender, nicht Empfänger.
4. **Der Akteur kommt aus dem Token.** Was die Instanz hineingibt (übersetzt oder direkt), muss ein Akteur des Tokens dürfen; er ist der Akteur der
   Kette. Kommen mehrere in Frage, nimmt der Start den ersten in der Reihenfolge des Tokens, und die Werkbank zeigt einen Hinweis.
5. **Eine Art Übersetzung, ein Ort.** Alle Übersetzungen liegen in `<Wurzel>.Uebersetzungen/<Bereich>/Uebersetzungen.cs`. Die Regel „was ein laufender
   Graph ausgibt, wird nach dem Typ übersetzt“ gilt genauso für das, was eine laufende Instanz ausgibt. Bereich ist die Domäne des Ziels; geht die
   Übersetzung nur zwischen Katalogen (wie `DateiGefunden ↦ LiesBild`), ist es der Katalog des Ziels (`Bildvorschau`).
6. **Annahme:** Der Webhook bleibt eine Funktion ohne eigene Rechnung, `Webhook(Webhookkonfig) : IFunktion, IAnnahme<Aufruf>`: Der Rechnerdienst nimmt
   auf dem Port der Instanz an und gibt den `Aufruf` hinein wie eine Ausgabe der Funktion. Pfad und Schlüssel sind Werte der Instanz wie heute.
7. **Apps sind nur Software:** `record X : IApp<TClient>` ohne Parameter. CQRS125 wird schmaler (ein Record ohne Parameter), CQRS126 entfällt; die
   App-Instanz verliert `Quellen`.
8. **Die Laufzeit bleibt, was sie ist**, nur ohne Quellen-Wort: Je Instanz einer Funktion ohne Eingang läuft im Rechnerdienst ihres Rechners ein
   Läufer (heute `QuellLaeufer`), der über dieselbe Hineingabe hineingibt (Ids aus der Kennung, `Abgabe` wartet auf die Quittung). Nichts steht im Log,
   das Framework sichert für die Instanz nichts. Invariante 6 bekommt den Wortlaut: „Was eine Funktion ohne Eingang meldet, steht nicht im Log …“.

## Der Editor

Erst die Fläche, die Modale danach.

- **Rechner-Karte:** je Instanz einer Funktion eine Zeile „ƒ linie1 · Dateiwaechter“, darunter je Ausgabe ein **Ausgangsport** („DateiGefunden 0..n“)
  und die ersten Werte. Neben den App-Instanzen, in derselben Karte. Keine neue Spalte.
- **Kanten:** vom Ausgangsport der Instanz zur Übersetzung in der vorhandenen Spalte Übersetzungen (im Band ihres Bereichs) und von dort zum Ziel —
  nie direkt zu einem Kopf (eine Meldung ist kein Command). Der Akteur steht an der Zeile („für 👤 KameraSystem“), die Kante läuft nicht über ihn.
- **Klick auf einen Ausgangsport** wie heute am Ausgang eines Graphen: die passenden Ziele leuchten (Commands an Aggregaten und neu auch Köpfe von
  Graphen), ein Klick legt die Übersetzung an.
- **„＋ Instanz“ an der Rechner-Karte** wählt eine Funktion ohne Eingang, fragt den Namen und das Token und schreibt `funktionen/<instanz>.json`.
- **✎ an der Zeile** öffnet die Werte ihres Konfig-Records in der Zeile, jede Änderung ein Patch mit ↶.
- **Im Katalog-Modal** steht eine Funktion ohne Eingang wie jede Funktion, nur ohne Spalte Eingänge; „＋ Funktion“ fragt, ob mit oder ohne Eingang.
- **Wegfallen** im Modal „Akteure, Clients und Apps“: die Verwirklichungen am Akteur, die Quellen an der App, „＋ Quelle“, „＋ Verwirklichung“.

## Schritte

Jeder Schritt baut, wird lokal gebaut und, soweit sichtbar, in der Werkbank im Browser geprüft. Suiten nur auf dem Server und nur auf Tobis Wort
(Fokus Editor). Commit nur auf Tobis Wort.

### Schritt 1 — Das Code-Modell und die Laufzeit (baut erst als Ganzes)

- Verträge: `IQuellart` weg, `IMeldung` bleibt eine Meldung, die Funktion ohne Eingang in `Funktionsvertrag`/`Funktionsform` (statt `Lausche`), `IAnnahme`
  an einer Funktion; `UebersetztAttribute` weg.
- Generatoren und Analyzer: der Baustein einer Funktion ohne Eingang (`FunktionsBausteinGenerator`), die Regeln aus Entscheidung 1 (nie im Graphen,
  kein `IZustand`, nicht beides), CQRS121 (eine Meldung ist ein Command ohne Ziel), CQRS125/126, Lage (keine Übersetzung mehr bei den Akteuren),
  `Projektstruktur`/`Lageart`.
- `Core/Katalog`: Dateiwächter, Taktgeber, Webhook als Funktionen.
- Umgebung und Laufzeit: `funktionen/<instanz>.json` im Lader, der geprüfte Plan je Instanz (heute `Eingaenge.Aus`), der Rechnerdienst und die Werkbank
  starten Instanzen statt Quellen; App-Instanzen ohne `Quellen`.
- Beispiel und Prüfdomäne: `DateiGefunden_LiesBild_1` nach `Domain.Uebersetzungen/Bildvorschau/`, `KameraApp` und `Linienrechner` weg,
  `umgebungen/*/apps/linie1.json` wird `funktionen/linie1.json`; dasselbe in der Prüfdomäne und der Fremddomäne der Sonde.

### Schritt 2 — Werkzeuge und Sicht

Extractor (`DomainExtractor`, `ModellMapper`), Sicht (ohne Quellen und Verwirklichungen; Instanzen der Funktionen je Rechner mit Ports und Kanten),
Grammatik, Scaffolder, `--check`, `--sonde` (die Sonde braucht eine Funktion ohne Eingang mit zwei Ausgaben und eine Annahme), `--grammatik`.

### Schritt 3 — Die Fläche

Erst die Anzeige (Zeilen der Instanzen mit Ausgangsports, Kanten zur Übersetzung bzw. zum Kopf), dann die Gesten (Klick am Ausgangsport,
„＋ Instanz“), dann ✎ an der Zeile. Danach die Modale aufräumen.

### Schritt 4 — Abschluss

Kapitel (docs/04 §4.7 wird „Funktionen ohne Eingang“, docs/10 §10.9 und Entscheidungen, docs/11 Invariante 6, docs/07, docs/konzept-akteure.md),
CLAUDE.md (Invariante 6, W8, Tabelle „Wo was liegt“), die Tests der Quellen im Prüfstand umbenannt und angepasst. Der Plan geht in den Git-Verlauf.

## Risiken

- **Schritt 1 ist groß.** Rund 85 Dateien nennen heute Quellen (Verträge, zwei Generatoren, drei Analyzer, Laufzeit, Rechnerdienst, Werkbank, Werkzeuge,
  Tests, Doku). Er baut erst am Ende; dazwischen hilft nur die Reihenfolge Verträge → Generatoren → Laufzeit → Beispiel.
- **Die Fläche kommt erst in Schritt 3**, obwohl der Editor das Ziel ist. Anders geht es nicht: Der Editor zeigt nur, was der Code sagt (W1, W2).
- **Eine Meldung ohne Übersetzung:** Meldet eine Funktion ohne Eingang der Anwendung etwas, das keine Übersetzung nimmt, warnt der Build (CQRS126); der
  Start bricht für jede Instanz, deren Meldung niemand übersetzt. Nehmen sie zwei Übersetzungen, ist das eine Gabel und erlaubt.
- **Tests:** Die Garantie-Tests der Kennung aus dem Inhalt bleiben die Aussage; sie bekommen nur neue Namen. Laufen werden sie erst, wenn Tobi
  Laufzeit-Tests wieder will.
