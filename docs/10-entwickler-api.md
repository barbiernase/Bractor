# 10 — Entwickler-API: Wie schreibe ich X?

Stand 2026-11-14, gegen den Code geprüft. Dieses Kapitel ist die **eine Quelle für die Grammatik**: welche Bausteine es gibt, wie man sie
schreibt, wer was hört und erzeugt, welche Regel der Build prüft und welche Entscheidungen dahinter stehen. Wie es zur Laufzeit läuft, steht in
[03](03-schreibseite.md) (Schreibseite), [04](04-konsum-und-prozess-maschine.md) (Konsum, Graphen, Uhr) und
[06](06-transport-multinode-betrieb.md) (Transport, Clients); was garantiert ist, in [11](11-garantien.md); wo etwas liegt, in
[07](07-projektstruktur.md). Die Beispiele stammen aus der Sonde (`GraphExtractor.Kern/Sonde/*.cs.txt`), einer fremden Domäne, die jede
allgemeine Primitive einmal benutzt; die Beispieldomäne (Bildpaare, Datensätze, Training) und die Prüfdomäne sind Prüflinge, nicht der Maßstab.

## 10.1 Das Modell in wenigen Sätzen

Das **Log in Postgres ist die einzige Wahrheit.** Geschrieben wird es nur von **Aggregaten** (was sie entschieden haben) — jedes Mal genau einmal.
**Projektionen** lesen das Log ab ihrer eigenen Position, falten Events in ihren Store und geben nichts aus. Gerechnet wird vor dem Aggregat in
**Graphen**: eine **Funktion** ist eine Klasse mit typisierten Ports, ein Graph nennt Funktionen als Knoten, jede Kante steht als
`[Von(nameof(…))]` am nehmenden Knoten, jeder Kopf als `[Kopf]`; ein Graph läuft als **Instanz** mit eigener Konfig, jede Kopf-Nachricht startet eine **Kette**. Eine **Funktion ohne Eingang** rechnet von selbst und
läuft als Instanz auf einem Rechner; eine Übersetzung macht aus ihrer Meldung den Command. Zwischen allen fließen **Commands**; was einen Graphen verlässt, wirkt genau einmal über die Inbox seines Ziels. **Akteure** stehen
draußen: sie geben hinein, was sie dürfen, und bekommen, was sie hören (Events und Hinweise); ein **Client** ist die Software, die Akteure
verkörpert — was nach einem Fakt weitergeht, stößt ein Client an, der es hört (Reaktion).

Der Entwickler schreibt nur, *was* fachlich passiert — in der **Signatur** einer Methode und in der Basisliste eines Records. `Auf(VorschauErstellt
vorschau)` heißt „dieser Knoten rechnet, sobald eine Vorschau ankommt“, der Rückgabetyp sagt, was herauskommt; `record
Bildaufbereitung([Kopf] Bildeinlesen Einlesen, [Von(nameof(Einlesen))] Bildverkleinerung Verkleinern, …) : IGraph` sagt, welche Knoten zusammen
rechnen und wer von wem bekommt. *Wie* es läuft (Cursor, Weckruf, Ordnung,
Exactly-once, Partition, offene Eingänge, Ketten, Orte), wählt der Generator aus diesen Code-Fakten; nichts davon taucht im Fachcode auf
(Invariante 5).

| Baustein | tut | Laufzeit |
|---|---|---|
| **Aggregat** | entscheidet: Command rein, Events, Hinweise und Fristen raus, nie ein Command; einziger Schreiber seines Streams; darf direkt gefragt werden | virtueller Actor je `Id<T>` (Bündel, Inbox-Tabelle, Passivierung, Snapshot) — [03](03-schreibseite.md) |
| **Projektion** | hört Events, schreibt ihren Store über Fähigkeiten, gibt nichts aus | `BatchLeser` je (Projektion, Partition) — [04](04-konsum-und-prozess-maschine.md) §4.1, §4.3 |
| **Reader** | beantwortet Queries über Lese-Fähigkeiten | im Query-Dienst des Hosts |
| **Funktion** | ein Knoten: je `Auf` eine Nachricht rein, gerechnet je Ankunft (ein Event nur als Antwort auf den eigenen Command), Commands und Hinweise raus; optional Zustand und Technik | Parent je Knoten und Instanz, Kinder bis `Parallel` — §4.4 |
| **Graph** | nennt Knoten (Funktionen, Graphen, eine Funktion auch mehrfach); jede Kante als `[Von(nameof(…))]` am nehmenden Knoten, jeder Kopf als `[Kopf]`; läuft als Instanz, je Kopf-Nachricht eine Kette; jede Kante gesichert oder verlierbar | Graph-Actor je Instanz und Cluster-Knoten — §4.4 |
| **Funktion ohne Eingang** | meldet, was draußen geschieht: ein `Auf` ohne Nachricht, ein Strom von Meldungen (`IMeldung`; eine Annahme `IAnnahme<Aufruf>` rechnet nicht, sie nimmt an); nie ein Knoten, kein gesicherter Zustand — eine Übersetzung nach dem Typ macht aus ihrer Meldung den Command (Katalog: `Dateiwaechter`, `Taktgeber`, `Webhook`) | je Instanz (`funktionen/<instanz>.json`: Rechner, Token, Werte) im Rechnerdienst ihres Rechners (`Host.Rechner`) ein Läufer, der über die Leitung hineingibt; eine Annahme auf dem Port der Instanz (`POST /eingang/webhook/<Pfad>`) — §4.7 |
| Store, Technik | Speicher hinter Projektion/Reader bzw. Technik im Konstruktor einer Funktion | – |
| **Akteur**, **Client** | wer was hineingibt und was zu ihm kommt; welche Software für welche Akteure spricht | Sitzung als Actor je Verbindung, Verteiler je Knoten; Reaktionen über den Läufer im Client — [konzept-akteure.md](konzept-akteure.md) |
| *eingebaut:* Uhr, Verteiler | macht aus fälligen Fristen Commands; stellt Pushes und Hinweise an Clients zu | – |

**Warten und Zusammenführen** sind Zustand, keine Form der Eingänge: ein `Auf` nimmt eine Nachricht und rechnet, sobald sie ankommt. Die eine
Ausnahme liegt auf der Leseseite: eine Projektion kann Events eines Schlüssels **bündeln** (`Buendel<A, B>`, §10.3.2) — ohne Zustand, gegen das Log. Was
zusammengehört, trägt die Nachricht mit; sonst führt der Zustand eines Knotens (`IZustand<T>`) oder ein **Aggregat** zusammen — fremde
Rückmeldungen, alle Elemente zählen, zurücknehmen, eine Frist überwachen: ein Vorgang ist ein Aggregat mit der Vorgangs-Id, Zeit ist eine Frist. Einen Dirigenten, eine Saga oder einen Builder gibt es nicht; die Kanten eines Graphen stehen als
Attribute an seinen Knoten (§10.3.4, §10.3.7).

## 10.2 Nachrichten

| Nachricht | Bedeutung | Garantie | Code |
|---|---|---|---|
| **Command an ein Aggregat** | Absicht an genau ein Aggregat | wirkt genau einmal (Command-Id, Inbox) | `record … : ICommand<TAggregat>` mit `Id<TAggregat> AggregateId`; ein anlegender Command zusätzlich `ICreationCommand` |
| **Command ohne Ziel** | Absicht an genau einen Empfänger, den der Absender nicht nennt: im Graphen die Knoten, die seinen Erzeuger in `[Von]` nennen, sonst den Kopf genau eines Graphen; gesendet von Knoten eines Graphen und von Akteuren (`IDarf`), nie aus einem Decide | am Kopf durabel bis zum „fertig“ der Kette (offener Eingang); zwischen Knoten als Aufruf von Parent zu Parent; nie im Log | `record … : ICommand` |
| **Event** | Fakt im Log, nur aus einem Decide | durabel; wirkt bei jedem Hörer genau einmal | `record … : IEvent` |
| **Hinweis** | flüchtig: Ablehnung, Fortschritt, „nicht lesbar“, Live-Anzeige — nur an Akteure draußen | höchstens einmal, nie im Log | `record … : ITransientEvent` |
| **Query** | Frage, wirkt nicht | synchron | `record … : IQuery` |
| **Antwort** | Rückgabe eines Readers oder Aggregats | trägt den Stand der gezeigten Ids | `record … : IQueryResponse` |
| **Frist** | „schick mir Command C nach Zeit t“ | mindestens einmal gefeuert, genau einmal wirksam | `Frist<TCmd>` als Ausgabe eines Decide |

Es gibt **keine Marken im Log**: ob ein Command gewirkt hat oder abgelehnt wurde, hält die Inbox-Tabelle je Command-Id (eine Wiederholung liefert
dieselbe Antwort). Ist eine Absage für einen Ablauf wichtig, ist sie ein **Fakt** (Event) — das entscheidet der Modellierer über den Typ; sonst
ist sie ein Hinweis an die Sitzung. Kanten ohne eigene Nachricht: **Fähigkeit** (Store-Funktion als Parameter), **Technik** (im Konstruktor einer
Funktion), **Herkunft** (Parameter: Stream, Version, Log-Zeit, Akteur, `NeueId`, §10.4).

## 10.3 Wie schreibe ich …

Rückgaben sind immer ein konkreter Typ, `OneOf<…>` konkreter Typen, `IEnumerable<…>` bzw. `IAsyncEnumerable<…>` (Strom), jeweils auch als `Task<…>`.
**Was entstehen kann, steht nur in der Signatur** (R1); Generatoren, Extractor und Editor lesen keine Rümpfe.

### 10.3.1 … ein Aggregat

Ein Aggregat ist ein `partial` State mit einem `Decider` (entscheiden, fragen) und einem `Applier` (falten). Decider und Applier dürfen in eigenen
Dateien stehen (`partial`).

```csharp
public record MeldeSchaden(Id<Schadensfall> AggregateId, Guid LeserId) : ICommand<Schadensfall>, ICreationCommand;
public record SchadenGemeldet(Guid LeserId) : IEvent;
public record SchadenExistiert(Id<Schadensfall> Id) : ITransientEvent;                // Hinweis: flüchtige Ablehnung

public partial class Schadensfall : IState
{
    public bool Gemeldet { get; set; }

    public partial class Decider : IDecider<Schadensfall>
    {
        public IEnumerable<OneOf<SchadenGemeldet, SchadenExistiert>> Decide(MeldeSchaden c)
        {
            if (this.State.Gemeldet) { yield return new SchadenExistiert(c.AggregateId); yield break; }
            yield return new SchadenGemeldet(c.LeserId);
        }
    }

    public partial class Applier : IApplier<Schadensfall>
    {
        public void Apply(SchadenGemeldet e) { this.State.Gemeldet = true; }
    }
}
```

- Je Command ein `Decide`; jedes entschiedene Event hat ein `Apply`, jedes `Apply` ein entscheidendes Decide (R3). Ein Hinweis und eine Frist
  haben kein `Apply`.
- **Kein Command:** ein Decide gibt nur Events, Hinweise und Fristen aus — keinen Command, weder an ein Aggregat noch ohne Ziel (CQRS114). Was nach
  dem Fakt weitergeht, stößt ein Client an, dessen Akteur es hört: in der Sonde reagiert die Gutachterin auf `SchadenGemeldet` mit `SchaetzeSchaden`
  an den Kopf der Schadensbewertung (§10.3.6). Eine Ablehnung bleibt die einzige Ausgabe.
- **Frist:** `yield return new Frist<BrichPruefungAb>(new BrichPruefungAb(c.AggregateId), TimeSpan.FromSeconds(30));` — die Uhr schickt den
  Command zur Zeit an **dasselbe** Aggregat; ist der Vorgang dann fertig, ist er ein Noop (§10.3.7).
- **Direkte Abfrage:** `public OneOf<Leihstand, NichtVerliehen> Frage(HoleLeihstand q) => …` im Decider, synchron, nur lesend. Die Query nennt
  ihr Aggregat mit genau einem Glied `Id<TAggregat>`; der Actor antwortet auf dem committeten Stand, die Antwort zeigt das Aggregat mit seiner
  Version als OCC-Stand ([03](03-schreibseite.md) §3.2). Query und Antwort liegen bei der Schreibseite.
- Keine Uhr, kein Zufall, kein `Guid.NewGuid()`, kein Lesen fremder Daten (R11); keine Collections, die über Vorgänge wachsen.
- Eine Invariante über viele Objekte gehört in **ein** Aggregat: „keine zwei Benutzer mit derselben Adresse“ ist das Aggregat `Adresse` mit einer
  aus der normalisierten Adresse abgeleiteten Id (Sonde `Konten.cs.txt`).

### 10.3.2 … eine Projektion und ihren Store

```csharp
public interface INotiereAusleihe : IWriteStore { Task SchreibeAsync(LeihEintrag eintrag); }      // eine Fähigkeit = eine Funktion
public interface IZaehleOffene : IReadStore { Task<IReadOnlyList<LeihEintrag>> OffeneAsync(Guid leserId); }
public interface ILeihBuch : IStore, INotiereAusleihe, ISchliesseAusleihe, IZaehleOffene { }    // der Store bündelt

public sealed class LeihBuchSpeicher : MartenStore, ILeihBuch { … }                            // Klasse 1 über die Basis

public sealed class Leihliste : IProjektion                                                     // Kennung = Typname
{
    public Task Auf(Ausgeliehen e, Herkunft h, INotiereAusleihe notiere) => …;
}
```

- Form: `Task Auf(Event[, Herkunft], Schreib-Fähigkeiten genau eines Stores[, CancellationToken])`; je Event-Typ höchstens ein `Auf` (R2). Eine
  Projektion gibt nichts aus.
- **Bündel** ([04](04-konsum-und-prozess-maschine.md) §4.3.1): `Task Auf(Buendel<A, B, …> b, Herkunft h, …)` wird gerufen, sobald zum Schlüssel von
  jedem Event eines im Log steht, und bei jedem weiteren erneut (je Typ das neueste). Der Schlüssel folgt aus den Events — die eine gemeinsame `Id<T>`
  (Stream, wenn `T` das Event faltet, sonst sein Feld `Id<T>`); keine = global, mehrere = `[Ueber<T>]` am Parameter (R21). Ein Bündel heißt nach seinen
  Events. Was es über Streams hinweg je Schlüssel festhält, schreibt es bedingt nach `h.Sequenz`:
  ```csharp
  public Task Auf([Ueber<Rechnung>] Buendel<RechnungGestellt, GutschriftGebucht> b, Herkunft h, ISchreibeGutschrift s)
      => s.GutgeschriebenAsync(b.Erstes.Rechnung, b.Erstes.Betrag, b.Zweites.Betrag, h);
  ```
- Fähigkeiten nur als Parameter, nie in Konstruktor oder Feld, nie `new …Store()` (R8). Eine Projektion schreibt in genau einen Store (R9); zwei
  Ziele sind zwei Projektionen.
- **Store-Klasse** (R14): die Implementierung erbt bzw. implementiert genau eine — `IAtomaresZiel` (Klasse 1, Wirkung und Fortschritt in einer
  Transaktion; Basis `MartenStore`), `IWiederholungsfestesZiel` (Klasse 2, jede Schreib-Fähigkeit nimmt die `Herkunft` und schreibt bedingt oder mit
  Event-Identität im Schlüssel; Basis `DateiZiel`), `INurMindestensEinmal` (Klasse 3, nur mit `[MindestensEinmal]` an der Projektion; Basis
  `DateiSink`). Jeder Treiber besteht den allgemeinen Store-Test (`Storetest`, [04](04-konsum-und-prozess-maschine.md) §4.3).
- Ein Read-Model mit `Id<T> Id` ist `partial` (der Generator ergänzt die Speicher-Identität `Schluessel`); in ein **geteiltes** Read-Model
  (`IGeteiltesReadModel`) schreiben mehrere Streams.
- Neuaufbau über Generationen (neues Ziel aufbauen, dann umschalten); für Klasse 1 ist es Leeren.

### 10.3.3 … einen Reader

```csharp
public sealed class Importauskunft : IReader
{
    public async Task<OneOf<ImportstandAntwort, ImportUnbekannt>> Frage(HoleImportstand q, IFindeImportstand finde) => …;
}
```

Form: `Frage(Query, Lese-Fähigkeiten[, CancellationToken])`. Der Reader nennt keine Projektion: dahinter steht, wer in denselben Store schreibt.
Die gezeigten Ids findet der Generator in den `Id<T>`-Feldern von Antwort und Query; der Stand je Id kommt aus dem Fortschritt der Projektion.
Eine Query hat genau ein Ziel — einen Reader **oder** ein Aggregat (R4).

### 10.3.4 … eine Funktion und einen Graphen

```csharp
// Funktionen: Klassen, Ports = Typen (Sonde Gebuehren.cs.txt)
public sealed class Schadensaufnahme : IFunktion                                       // WAHL: genau einer der Fälle je Aufruf
{
    public OneOf<SchadenErfasst, BegutachteVorOrt, NichtSchaetzbar> Auf(SchaetzeSchaden s) => …;
}
public sealed class Schadensschaetzer(IWertTabelle tabelle) : IFunktion                 // KETTE, Schritt 1: Technik im Konstruktor
{
    public async Task<SchadenGeschaetzt> Auf(SchadenErfasst e) => …;
}
public sealed class Gutachtenanfrage(GutachtenKonfig konfig) : IFunktion                // Schritt 2: Konfig-Record (Werte am Knoten), trägt den Betrag mit
{
    public async Task<GutachtenErhalten> Auf(SchadenGeschaetzt g) => …;
}
public sealed class MahnungNachSchaetzung : IFunktion                                  // Schritt 3: rechnet aus dem, was die Nachricht mitträgt
{
    public EroeffneMahnung Auf(GutachtenErhalten g, Herkunft h) => new(h.NeueId<Mahnvorgang>(), g.Betrag + g.Zuschlag);
}

// Graph: Knoten als Parameter, der Kopf als [Kopf], jede Kante als Von am nehmenden Knoten
public sealed record Schadensbewertung(
    [Kopf] Schadensaufnahme Aufnahme,
    [Von(nameof(Aufnahme))] Schadensschaetzer Schaetzung,
    [Von(nameof(Schaetzung))] Gutachtenanfrage Gutachten,
    [Von(nameof(Gutachten))] MahnungNachSchaetzung Mahnung) : IGraph;
```

- **Funktion:** eine Klasse `: IFunktion` (eine Schnittstelle mit `IFunktion` ist CQRS100). Je `Auf` genau **eine Nachricht** (ein Command
  ohne Ziel), dazu optional `Herkunft`, Lese-Fähigkeiten und ein `CancellationToken`; mehrere `Auf` sind mehrere Operationen desselben
  Knotens, je Eingangstyp höchstens eines (R2). Ein Event hört eine Funktion nur als **Antwort** auf ihren eigenen Command an ein Aggregat (das Ziel
  entschied es, CQRS108), einen Hinweis nie.
- **Ein Eingang je Auf (GR-EINGANG):** ein `Auf` rechnet je ankommender Nachricht; mehrere Nachrichten, `T?`, `OneOf<…>` oder
  `IReadOnlyList<T>` als Eingang sind CQRS100 mit Hinweis. Zusammenführen: die Nachricht trägt mit, was danach gebraucht wird; sonst je Nachricht
  ein `Auf` und der Zustand des Knotens hält die erste bis zur zweiten; was fachlich zählt (alle Elemente, fremde Rückmeldungen), zählt ein
  Aggregat. Ein Ausgang `T` liefert genau einen, ein `OneOf`-Fall keinen oder einen, ein Strom keinen bis viele — je Element eine Nachricht.
  Folge, Gabel, Wahl und Je sind so Formen der Ausgaben; Zusammenführen, Sammeln, Rennen und Warten stehen im Logik-Code.
- **Ausgaben:** Commands und Hinweise — kein Event, kein `void`, kein `T?`, kein `ValueTask`; ein leerer Strom heißt „nichts“ (CQRS100). Ein Strom
  (`IAsyncEnumerable`): jede Ausgabe geht hinaus, bevor die nächste kommt.
- **Graph:** `record X(Knoten …) : IGraph` in `Graphen.cs`; jeder Parameter ist ein Knoten (Name = Konfig-Schlüssel, Typ = eine Funktion — eine
  generische mit Typargument — oder ein Graph), die Reihenfolge bedeutet nichts; dieselbe Funktion darf mehrfach stehen (je Knoten eigene Konfig).
  **Kanten** stehen am nehmenden Knoten: `[Von(nameof(A), nameof(B))]` nennt die Knoten, von denen er bekommt, und jede genannte Quelle speist die
  Ports, deren Typ sie ausgibt (mindestens einen; nur `nameof` eines anderen Parameters, kein Name doppelt). Ein **Kopf** trägt `[Kopf]` und nimmt
  von außen, was keine genannte Quelle speist — je Eingangstyp genau einer; ein Knoten darf beides tragen. Jeder Knoten trägt eins davon; ein Graph ohne
  Kopf ist ein Fehler. Was ein Knoten ausgibt und kein Knoten über `Von` von ihm nimmt, verlässt den Graphen. Kreisfrei über die Knoten (eine Kette `Bild → Bild → Bild` ist kein Kreis); ein Graph im Graphen ist eine Schachtel mit seiner
  Signatur — `Von` an ihm speist seine Köpfe, `[Kopf]` an ihm macht sie zu Köpfen des äußeren, `Von(nameof(Schachtel))` nimmt seine Ausgänge
  (CQRS115: GR-GRAPH, GR-KANTE, GR-KOPF). Eine Funktion in keinem Graphen läuft nie (CQRS117). Passt ein Typ nicht, ist der Adapter eine
  eigene kleine Funktion — Klebecode zwischen Knoten gibt es nicht. Zeigen: `dotnet run --project GraphExtractor -- --graph <Typ>`.
- **Genau einmal** ohne Festhalten: der Kopf einer Kette ist ein offener Eingang, bis ihr „fertig“ über die gesicherten Kanten zurückkommt; rechnet
  ein Knoten erneut, wirkt von jedem Command der erste (Ids aus der Nachricht, dem Knoten und der Stelle; die Inbox des Ziels verwirft das Zweite).
  Eine verlierbare Kante (`[Von(nameof(A), Verlierbar = true)]`) hält den Kopf nicht auf; was auf ihr verloren geht, kommt nicht wieder. Eine Funktion, die draußen
  etwas bewirkt (eine Datei schreibt), muss Wiederholung vertragen.
- **Übersetzung** zwischen Katalog und Domäne (R22): Funktionen und Graphen liegen nur in Katalogen (domänenneutral, `Guid` statt `Id<T>`); eine
  Anwendung macht sie mit Übersetzungen domänenspezifisch — eigene Klassen `{TSource}_{TTarget}_{n}(TSource source) : ITranslate<TSource, TTarget>` in
  `<Wurzel>.Uebersetzungen/<Bereich>/Uebersetzungen.cs` (das einzige Projekt der Anwendung neben Speicher, Akteuren und Komposition, das Kataloge
  referenziert; die Domäne bleibt rein). Der Konstruktor nimmt die Quelle, `Translate()` baut das Ziel aus ihren Feldern, ohne Logik
  (`Guid` ⇄ `Id<T>` als `new(source.Feld)` bzw. `source.Feld.Wert`); der Compiler prüft es, der Editor schreibt `Translate()` aus der Verdrahtung. Wohin sie gehört, sagt nur der Typ: jede
  Ausgabe eines laufenden Graphen mit Typ `TSource` (Ausgang oder Zwischenstand), die Nachricht eines Clients am Kopf, jedes Event aus dem Log
  („wenn X, dann Y“: `TSource` ist ein Event, der Konstruktor darf dahinter `Herkunft h` nehmen, CQRS123). Ein Ausgang eines laufenden Katalog-Graphen ohne Empfänger ist CQRS120.

  ```csharp
  // Pruefdomaene.Uebersetzungen/Messung/Uebersetzungen.cs — Client ↦ Katalog Rechenwerk (Kopf), dessen Ergebnis ↦ Aggregat
  public sealed class HochrechnungAngefordert_Skalieren_1(Id<Messstelle> Stelle, double Wert) : ITranslate<HochrechnungAngefordert, Skalieren>
  {
      public Skalieren Translate() => new(Bezug: Stelle.Wert, Wert: Wert);
  }
  ```
- **Neue Ids** nur abgeleitet: `h.NeueId<T>()` bzw. `h.NeueId<T>(zweck)`, in einem Katalog ohne Aggregat-Typ `h.NeueId(zweck)` — ein `Guid`, den
  die Übersetzung zur `Id<T>` macht (R13).
- **Technik** (R10): jede Schnittstelle oder Klasse im Konstruktor einer Funktion, die weder Konfig-Record noch `ILogger<T>` noch `IZustand<T>` ist —
  ohne Marker, nur im Konstruktor (CQRS089), bindbar (CQRS090–092). Sie läuft im Prozess ihres Halters, lädt beim ersten Aufruf und wird über
  `IAsyncDisposable` freigegeben; bei mehreren Umsetzungen wählt der Knoten der Instanz (`Technik`).
- **Zustand** (R19): `IZustand<T>` im Konstruktor einer Funktion oder einer Technik-Umsetzung; sonst keine veränderlichen Felder (CQRS105). Er ist
  gesichert je Instanz und Knoten, wenn der Aufruf und alle früheren beendet sind, mit ihren Kennungen (nach einem Absturz zählt nichts
  doppelt); eine Instanz mit Zustand rechnet im Cluster auf genau einer
  Aktivierung. Was fachlich gelernt wird, gehört in eine Projektion, die Funktion liest es über eine Lese-Fähigkeit.

  ```csharp
  public sealed class Prognosemodell(IZustand<Gewichte> gewichte, IStatistik statistik) : IFunktion      // Sonde Vorhersage.cs.txt
  {
      public IEnumerable<OneOf<VermerkePrognose, Unwetter>> Auf(Geglaettet<Kurzfenster> kurz) => …;   // hält kurz im Zustand,
      public IEnumerable<OneOf<VermerkePrognose, Unwetter>> Auf(Geglaettet<Langfenster> lang) => …;   // rechnet, wenn beide da sind (Wahl)
  }
  ```

### 10.3.5 … eine Instanz und eine Funktion ohne Eingang

Ein Graph läuft erst als **Instanz**: eine Datei je Instanz in der Umgebung, `umgebungen/<name>/graphen/<instanz>.json`, mit `Graph`, den `Straenge`
(so viele Ketten rechnet sie zugleich, je Host; 1 = eine nach der anderen; `Parallel` am Knoten bleibt seine Obergrenze) und je Knoten (Pfad bei inneren
Graphen) die Felder seiner Konfig-Records sowie `Parallel`, `Warteschlange`, `Wiederholungen`, `Vorwaermen`, `Zeitlimit`, `Technik`. Je Umgebung läuft
ein Graph genau einmal. `Rechner` legt die Instanz auf einen Rechner des Backends fest (Pool und Backend der Umgebung, [06](06-transport-multinode-betrieb.md) §6.5),
etwa ein Modell auf seine GPU; mit Zustand ist er
im Cluster Pflicht, ohne läuft die Instanz auf jedem Host. Den Akteur einer Kette bringt ihr Auslöser mit. Der Start prüft jede Instanz gegen ihren
Graphen ([04](04-konsum-und-prozess-maschine.md) §4.4).

Eine **Funktion ohne Eingang** meldet, was draußen geschieht: eine Klasse `: IFunktion` mit genau einem `Auf(CancellationToken)` ohne Nachricht
(oder eine Annahme, unten), deren Strom **Meldungen** gibt (`record … : IMeldung`, je Element mit seiner `Kennung` aus dem Inhalt — kein Command;
mehrere Meldungen als `IAsyncEnumerable<OneOf<A, B>>`). Ihr Konstruktor nimmt dasselbe wie der einer Funktion, nur kein `IZustand<T>`. Das Framework
bringt drei mit (`Core/Katalog`: `Dateiwaechter` → `DateiGefunden`, `Taktgeber` → `Takt`, `Webhook` → `Aufruf`); eine eigene liegt in einem Katalog
(Sonde `Katalog.Sensorabfrage.cs.txt`: `Sensorabfrage` mit Konfig und Technik, meldet `Rohwert` oder `Sensorausfall`). Sie ist **nie ein Knoten**
(CQRS115). Aus ihrer Meldung macht eine **Übersetzung nach dem Typ** den Command — an ein Aggregat oder an den Kopf eines Graphen, am selben Ort wie
jede Übersetzung:

```csharp
// Domain.Uebersetzungen/Bildvorschau/Uebersetzungen.cs
public sealed class DateiGefunden_LiesBild_1(DateiGefunden source) : ITranslate<DateiGefunden, LiesBild>
{
    public LiesBild Translate() => new(Name: source.Name, Pfad: source.Pfad, Groesse: source.Groesse, ErkanntAm: source.ErkanntAm);
}
public sealed record KameraSystem : IAkteur, IDarf<LiesBild>;                 // Domain.Akteure/Akteure.cs
```

Laufen tut sie als **Instanz auf einem Rechner** — eine Datei je Instanz (`umgebungen/<name>/funktionen/linie1.json`: `Funktion`, `Rechner`,
`Token`, wahlweise `Technik`, flach die Werte ihrer Konfig; beliebig viele Instanzen je Funktion), im **Rechnerdienst** dieses Rechners
(`Host.Rechner`): ein Läufer, der über die Leitung hineingibt wie eine App, im Namen des ersten Akteurs des Tokens, der darf, was die Übersetzungen
machen. Was sie meldet, steht nicht im Log, und das Framework sichert für sie nichts: sie merkt sich selbst, was sie gesehen hat; meldet sie nach einem
Neustart erneut, ergibt dieselbe Kennung dieselben Ids, und das Backend verwirft die Wiederholung ([04](04-konsum-und-prozess-maschine.md) §4.7).

```json
{ "Funktion": "Dateiwaechter", "Rechner": "localhost", "Token": "sim-kamerasystem", "Pfad": "${env:HOME}/cqrs-sim/${branch}/DateiErkannt" }
```

Der **Webhook** rechnet nicht, er ist eine **Annahme** (`public sealed class Webhook(Webhookkonfig konfig) : IFunktion, IAnnahme<Aufruf>`): was sie
meldet, steht im Typargument, und der Rechnerdienst ihrer Instanz nimmt ihre Aufrufe auf dem Port der Instanz an — `POST /eingang/webhook/<Pfad>`, Kopf
`kennung` Pflicht, Kopf `schluessel`, wenn die Instanz einen nennt; 202 erst nach der Quittung, sonst 503 „später“ (der Absender wiederholt mit
derselben Kennung). Ihre Werte nennen `Pfad` (je Umgebung eindeutig) und wahlweise `Schluessel`:

```json
{ "Funktion": "Webhook", "Rechner": "prod-1", "Port": 5130, "Token": "lieferant", "Pfad": "lieferant", "Schluessel": "${env:LIEFERANT_SCHLUESSEL}" }
```

### 10.3.6 … Akteure und Clients

```csharp
// Sonde Lesen.cs.txt
public sealed record Theke : IAkteur, IDarf<LeiheAus>, IDarf<GibZurueck>, IDarf<OffeneAusleihen>, IDarf<RueckgabeGescannt>,
    IHoert<NichtAusgeliehen>, IHoert<NichtSchaetzbar>, IHoert<LaufGescheitert>;              // Kenntnis: Hinweise
public sealed record Gutachterin : IAkteur, IDarf<EroeffneMahnung>, IHoert<MahnungEroeffnet>,
    IHoert<SchadenGemeldet>, IDarf<SchaetzeSchaden>;                                        // Reaktion: auf das Fakt den Kopf eines Graphen

public sealed record Lesesaal : IClient, IVerkoerpert<Theke>, IVerkoerpert<Archiv>;
```

Alles, was hineinkommt, kommt von einem Akteur, der es darf (`IDarf<T>`: Command, Query, Hinweis; R16). Was zu ihm kommt, hört er (`IHoert<T>`):
nur Events und Hinweise — einen Command hört kein Akteur (CQRS058). Auf ein Event kann ein Client **reagieren**: mit Commands aus dem `IDarf`
seiner Akteure, an ein Aggregat oder ohne Ziel an den Kopf eines Graphen; genau einmal über den Läufer im Client (Log ab der gesicherten Position,
Command-Ids aus Reaktion und Position, Ursache = das Event; [konzept-akteure.md](konzept-akteure.md) §5). Ohne Ausgabe ist ein Event oder Hinweis
**Kenntnis** (verlierbar). Ein **Client** ist ein Record, der
nur nennt, wen er verkörpert; über seine Leitung gehen genau `IDarf` und `IHoert` dieser Akteure. Wirksam ist „verkörpert ∩ Token“, für beide
Richtungen (R17). Umgesetzt wird ein Client von **Apps** — der konkreten Software, gegen deren Vertrag verbindlich entwickelt wird:

```csharp
// Apps.cs bei den Akteuren — eine App ist ein Record ohne Parameter, der den Client nennt, den sie umsetzt
public sealed record ArbeitsplatzApp : IApp<Arbeitsplatz>;
```

Eine App setzt alles um, was ihr Client sendet und hört (CQRS125: ein Record ohne Parameter, der sonst nichts nennt). Am Handshake nennt sich die App
(`GeneratedAppVertraege`, Hash je App); C#-Code erklärt sich mit `[assembly: IstApp<X>]`, Python erbt `<App>Basis`. Wo eine App läuft, sagt je
App-Instanz eine Datei der Umgebung (`apps/<instanz>.json`: Rechner, Port, Token, Start; docs/06 §6.5). Was ohne Software hineinkommt (Dateien, Takt,
Webhook), ist keine App, sondern die Instanz einer Funktion ohne Eingang (§10.3.5). Ausführlich: [konzept-akteure.md](konzept-akteure.md).

### 10.3.7 … einen Ablauf

Ein Ablauf über mehrere Aggregate ist ein **Vorgangs-Aggregat** plus **Graphen** eines Katalogs als Kanten, verbunden über Übersetzungen (Sonde
`Fluss.cs.txt`, `Katalog.Pruefung.*`, `Uebersetzungen.Leihwesen.cs.txt`): ein Akteur gibt eine Nachricht der Domäne hinein (`RueckgabeGescannt`),
eine Kopf-Übersetzung macht daraus den Eingang des Graphen; der Start legt den Vorgang an (`Starte` mit `h.NeueId("pruefung")`, übersetzt in
`StartePruefung`), dessen Event kommt über eine Übersetzung zurück (`PruefungGestartet` ↦ `Gestartet`); daraus gibt der Start als Strom je Seite eine
Nachricht (Je), der Prüfer meldet jede Seite dem Vorgang (übersetzt in `VermerkeSeite`), der mitzählt und nach der letzten abschließt; eine Frist
desselben Aggregats bricht nach Zeit ab. Was zusammengeführt, gezählt
oder zurückgenommen wird (fremde Rückmeldungen, Zählung, Kompensation), entscheidet das Aggregat; was danach ein Graph rechnen soll, gibt ein Client,
der auf das Fakt reagiert, an dessen Kopf. Die Zugehörigkeit fremder Events zum Vorgang ist ein **fachliches Feld** im Event (A2). Kompensation ist
ein Decide, das den Gegenzug als Fakt anfordert (Prüfdomäne: `PostenfreigabeAngefordert`); der Client macht daraus den Command an den Graphen.

## 10.4 Typisierte Ids und Herkunft

`Id<TAggregat>` ist das Ziel jedes Commands an ein Aggregat und der Verweis auf ein Aggregat überall sonst (Events, Commands ohne Ziel, Queries,
Antworten, Read-Models, Fähigkeiten). Wirkung: Routing über Typen ohne Konvention (Invariante 3); Antworten sagen, was sie zeigen (der Stand jeder
gezeigten Id kommt ohne Zutun mit); Editor und LLM sehen, worauf ein Feld zeigt. Auf Leitung, Log und Wire ist `Id<T>` eine UUID (Namensregel
`Abstractions/Idvertrag.cs`). Command-Ids leitet das Framework ab, nie der Entwickler.

Die **Herkunft** (`Abstractions/Herkunft.cs`) ist der Parameter, über den ein Baustein von seinem Eingang erfährt: `Stream`, `Version`, `Zeit`
(Log-Zeit, nie die Uhr des Hosts; aus einer Funktion ohne Eingang die Zeit ihres Elements), `Akteur`, `Id<T>()` (der Stream als Id eines Aggregats) und
`NeueId<T>(zweck)` — dieselbe Eingabe ergibt beim Wiederholen dieselbe Id. Ein Client darf neue Ids würfeln: er hält die Command-Id vor dem Senden
fest (Ausgangskorb).

## 10.5 Wer hört, wer erzeugt

Die Tabellen folgen der Grammatik (`DomainEditor/Grammatik.cs`, `Konsume` und `Erzeugungen`).

| Nachricht | darf in | Anzahl |
|---|---|---|
| Command an ein Aggregat | das Aggregat in seinem Typ | genau eins |
| Command ohne Ziel | die Knoten desselben Graphen, die ihn nehmen; sonst den Kopf genau eines Graphen | genau ein Empfänger |
| Event | Projektion; Akteur (`IHoert`: Reaktion oder Kenntnis); eine Funktion nur als Antwort auf ihren eigenen Command | beliebig viele |
| Event, vom Aggregat entschieden | sein `Apply` | genau das entscheidende Aggregat |
| Hinweis | Akteur draußen (`IHoert`, über den Verteiler an seine Sitzungen) | beliebig viele; nie Funktion, Projektion, Aggregat |
| Query | Reader **oder** Aggregat | genau eins |
| Frist | Uhr → Command an **dasselbe** Aggregat | genau eins |
| Fähigkeit | Projektion (schreibend), Reader und Funktion (lesend) | beliebig viele |
| Technik | Funktion (im Konstruktor) | beliebig viele |
| Antwort | der Fragende | – |

| Baustein | erzeugt | sonst nichts |
|---|---|---|
| Aggregat | Events, Hinweise, Fristen; Antworten auf direkte Queries | keine Commands |
| Projektion | Wirkungen in ihrem Store (nur Schreib-Fähigkeiten) | keine Nachricht |
| Reader | Antworten (nur Lese-Fähigkeiten) | – |
| Funktion | Commands (an Aggregate oder ohne Ziel), Hinweise; nach außen nur über Technik | keine Events |
| Akteur, Client | was die Akteure dürfen (`IDarf`): Commands, Queries, Hinweise; als Reaktion auf ein gehörtes Event Commands | – |
| Uhr | Commands aus fälligen Fristen | – |

## 10.6 Regeln und ihr Gegenstück im Build

Prüfen heißt Bauen (W5). Die Liste „Regel → Build-Gegenstück“ der Grammatik druckt `dotnet run --project GraphExtractor -- --grammatik` (aus
`DomainEditor/Grammatik.cs`); alle IDs mit Ort stehen in [05](05-generatoren-analyzer-proto.md) §5.3, die Garantien dazu in
[11](11-garantien.md) §11.10. Code-Kommentare zitieren die Regeln mit ihrer Nummer.

| # | Regel | geprüft durch |
|---|---|---|
| R1 | Der Ausgang steht in der Signatur (`Decide`, `Auf`, `Frage`), die Knoten eines Graphen mit `[Kopf]` und `[Von]` in seinem Record; der Graph entsteht nur daraus, nie aus Rümpfen | CQRS050, CQRS100, CQRS057, CQRS115 |
| R2 | Je Baustein und Eingangstyp höchstens ein `Auf` bzw. eine `Frage` | CQRS101 |
| R3 | Ein Command an ein Aggregat gehört genau einem Aggregat (`ICommand<TAggregat>`); jedes entschiedene Event hat ein `Apply` im selben Aggregat und umgekehrt; ein Decide gibt nur Events, Hinweise und Fristen aus, keinen Command | Compiler, CQRS010/011, CQRS079/080, CQRS114 |
| R4 | Eine Query hat genau ein Ziel (Reader oder Aggregat) | CQRS084/086, CQRS057 |
| R5 | Eine Frist steht nur in einem Decide und zielt auf einen Command des eigenen Aggregats | Generator (`Frist<TCmd>`), Prüfung beim Schreiben im Actor |
| R6 | Ein Kreis Graph → Command → Aggregat → Event → Reaktion eines Clients → derselbe Graph endet nur, wenn das Decide fortschreitenden Zustand trägt | **nicht im Build** (aus Signaturen nicht von einem Ablauf zu unterscheiden, GR-KREIS, docs/13 FB-5); der Test-Ablauf bricht einen Kreis ab (`Cqrs.Testing/Ablauf.cs`) |
| R7 | Ids sind typisiert; Command-Ziele sind `Id<T>` | Compiler, CQRS013 |
| R8 | Fähigkeiten nur als Parameter (eine Funktion je Fähigkeit, ein Store bündelt), nie in Konstruktor, Feld oder `new` | CQRS051, CQRS054, CQRS055 |
| R9 | Eine Projektion schreibt in genau einen Store | CQRS052 |
| R10 | Technik nur im Konstruktor einer Funktion bzw. einer Umsetzung, bindbar und eindeutig gewählt | CQRS089–092, Start-Prüfung (`BindeTechnik`) |
| R11 | Aggregate und Projektionen rechnen bei gleicher Eingabe gleich: keine Uhr, kein Zufall, kein `Guid.NewGuid()`, kein Lesen fremder Daten | CQRS102 |
| R12 | Eine Funktion ist eine Klasse, liest nie das Log und gibt nie ein Event aus: Ports sind Commands (ein Event nur als Antwort auf den eigenen Command), Ausgaben Commands und Hinweise | CQRS100, CQRS108 |
| R13 | Neue Ids auf der Server-Seite nur abgeleitet (`Herkunft.NeueId`) | CQRS104 |
| R14 | Jeder Store implementiert genau eine Store-Klasse; Klasse 3 nur mit `[MindestensEinmal]`; Schreib-Fähigkeiten eines Klasse-2-Stores nehmen die `Herkunft` | CQRS109, CQRS110, Start-Prüfung; Einhaltung: allgemeiner Store-Test |
| R15 | Die Garantie folgt dem Eingang: Event → genau einmal, Hinweis → höchstens einmal, Query → keine Wirkung | folgt aus den Typen |
| R16 | Alles von draußen kommt von einem Akteur, der es darf | Generator, Start-Prüfung, Akteur-Tor |
| R17 | Ein Client sendet, fragt und hört nur für die Akteure, die er verkörpert, geschnitten mit dem Token | CQRS063/064, CQRS093, CQRS095–097, Handshake |
| R18 | Die Hausregel für Actors: ein Weg je Absicht (nur Framework-Code) | CQRS112/113 |
| R19 | Zustand einer Funktion nur über `IZustand<T>` im Konstruktor | CQRS105, CQRS100 |
| R20 | Ein Command ohne Ziel hat genau einen Empfänger (im Graphen die Knoten, die seinen Erzeuger in `Von` nennen; sonst ein Graph-Kopf); ein Graph ist kreisfrei über seine Knoten, jeder Knoten trägt `[Kopf]` oder `[Von(nameof(…))]`, je Eingangstyp ein Kopf, ein `Auf` nimmt genau eine Nachricht (CQRS100); jede Instanz passt zu ihrem Graphen | CQRS116, CQRS115, CQRS117 (Warnung), Start-Prüfung (`GraphInstanzen.Aus`) |
| R22 | Eine Übersetzung (`class … : ITranslate<TSource, TTarget>` in `<Wurzel>.Uebersetzungen`) nimmt einen Command ohne Ziel, ein Event oder eine Meldung und erzeugt einen Command; ihr Konstruktor nimmt genau die Quelle (bei einem Event wahlweise dahinter die `Herkunft`), `Translate()` baut das Ziel vollständig (Compiler); ein Graph nennt sie nie als Knoten; ein Ausgang eines laufenden Katalog-Graphen hat einen Empfänger; ein Event, das eine Übersetzung nimmt, gibt irgendein Decide aus | CQRS119, CQRS121, CQRS115, CQRS120, CQRS123 |
| R23 | Ein Vorgang (`partial class … : IVorgang` in `<Wurzel>.Vorgaenge`) hat genau ein `Start` mit einem Event aus dem Log, sonst nur `Auf`; er gibt Commands an Aggregate, `Schritt<Hin, Zurueck>` (beide an dasselbe Aggregat), `Fertig`, `Abbruch`, `KeinZurueck` und merkt sich nichts | CQRS127–CQRS131 |
| R24 | Eine Funktion mit Signatur (`Fuehre`) nimmt und gibt Werte und Hinweise, nie eine Nachricht der Domäne; im Graphen `: IGraph<TKopf>` hat jeder Parameter genau eine passende Quelle; in die Domäne kommt ein Wert nur über eine Übersetzung an seinem Knoten ([04 §4.4b](04-konsum-und-prozess-maschine.md)) | CQRS132, CQRS133, CQRS119, CQRS121 |
| R21 | Ein Bündel (`Buendel<A, B, …>` als Eingang eines `Auf`) bündelt verschiedene persistente Events mit ableitbarem Schlüssel: eine gemeinsame `Id<T>`, sonst `[Ueber<T>]`; keine = global | CQRS057, CQRS118 |

Dazu die Projektstruktur ([07](07-projektstruktur.md), CQRS098): wo eine Primitive liegt, sagt die Tabelle `Abstractions/Projektstruktur.cs`.

## 10.7 Entscheidungen und Annahmen

Entschieden von Tobi; Code-Kommentare zitieren sie mit ihrer Nummer.

| # | Frage | Entscheidung |
|---|---|---|
| E1 | Geltungsbereich (Mandant, Daten-Rechte je Objekt) | nicht jetzt: im Zielbetrieb (interne Produktionsfirma) darf jeder alles; Akteur-Rechte nach Typ bleiben. Der Platz ist frei (§10.8). |
| E2 | Direkte Abfrage eines Aggregats | ja, als eigener Lesepfad neben dem Reader (§10.3.1) |
| E3 | Typisierte Ids | ja, Pflicht für Command-Ziele; in Antworten die Grundlage für feine Updates an Clients (§10.4) |
| E4 | Editor-Oberfläche | eine Fläche in acht Spalten in der Reihenfolge des Ablaufs (Rechner mit ihren App-Instanzen in der aktiven Umgebung, Clients, Akteure — darf, Graphen, Übersetzungen, Aggregate, Projektionen, Akteure — hört), darüber die Karte Backend, Domänen als Bänder, Nachrichten als Ports; Graph, Aggregat, Store, Akteure und Clients von innen als Modal; Konzept (Code) im Modal, Instanz (Konfig) auf der Fläche; gerechnet in der Sicht (§10.9) |
| E5 | Umsetzen | schrittweise, je Schritt auf Tobis Wort |
| E6 | Darf eine Funktion Zustand haben? | ja, gekapselt, kein Domänen-Zustand (Gewichte, ein Zähler, eine Gesehen-Liste); `IZustand<T>` im Konstruktor, gesichert je Instanz und Knoten nach fertigem Lauf; Gelerntes gehört in Projektionen |
| E7 | Was fließt zwischen Funktionen? | ein Command ohne Ziel, als Aufruf von Schritt zu Schritt, nie im Log (Invariante 6); kein eigener Nachrichten-Marker |
| E8 | Wie kommt er an? | im Graphen über die Kanten, die als `[Von(nameof(…))]` am nehmenden Knoten stehen; zwischen den Bausteinen über den Typ mit genau einem Empfänger (generierte Graph-Tabelle); an einen Kopf über einen offenen Eingang oder den Boten; kein Broker, keine Abos |
| E9 | C# und Python | eine Funktion läuft im Host; was draußen gerechnet wird, rechnet ein Client, der auf ein Fakt reagiert und Commands seines Akteurs zurückgibt; denselben Schritt je Umgebung zwischen Host und draußen umzuschalten ist bewusst aufgegeben |
| E10 | Lebenszyklus einer Funktion | kein eigener: Technik lädt beim ersten Aufruf, Freigabe über `IAsyncDisposable` |
| E11 | Nachrichtenarten | drei: Command (mit oder ohne Ziel), Event, Hinweis; dazu Query und Frist |
| E12 | Empfänger eines Commands | genau einer, vom Absender aus: Ziel im Typ → Aggregat; sonst der Knoten desselben Graphen; sonst der Kopf genau eines Graphen |
| E13 | Graph | ein eigener Typ (`IGraph`), Knoten als Parameter mit `[Kopf]` und `[Von(nameof(…))]` (ausdrückliche Kanten, eine Funktion auch mehrfach; aus Typen allein entsteht innen keine Kante), Ablaufformen als Formen der Ausgaben (Zusammenführen im Logik-Code); läuft als Instanz mit eigener Konfig, beliebig oft |
| E14 | Funktionen ohne Eingang | was draußen geschieht, meldet eine Funktion mit einem `Auf` ohne Nachricht (bzw. eine Annahme), nie ein Knoten; sie läuft als Instanz auf einem Rechner (im Rechnerdienst, über die Leitung, im Namen eines Akteurs ihres Tokens), eine Übersetzung nach dem Typ macht aus ihrer Meldung den Command; nicht im Log, kein gesicherter Zustand — genau einmal aus der Kennung eines Elements aus seinem Inhalt |
| E15 | Umgebung | ein Ordner (`umgebung.json` + `graphen/<instanz>.json` + `apps/<instanz>.json` + `funktionen/<instanz>.json`); je Graph eine Instanz, je App und je Funktion ohne Eingang beliebig viele (Rechner, Port, Token, Werte), geprüft gegen App bzw. Funktion, Token, Akteur und Übersetzung |
| E17 | Funktionen und Aggregate | voneinander isoliert: Funktionen und Graphen nur in Katalogen, die Domäne rein; dazwischen steht eine Übersetzung (`ITranslate<TSource, TTarget>`, vom Editor geschrieben, Routing über den Typ) in einem eigenen Projekt der Anwendung — ohne Logik. Nur Clients und Instanzen von Funktionen ohne Eingang stoßen Funktionen an (konzept-akteure §5) |
| E18 | Rechner und Apps | ein Pool von Rechnern (Name → Adresse), alles mit Ort nennt einen davon — die Backend-Karte (ein Rechner = Einzelknoten, mehrere = Consul), Graph-Instanzen mit Zustand, App-Instanzen (App, Port, Token), Instanzen der Funktionen ohne Eingang; jeder Prozess kennt seinen Rechner (`--rechner`, `CQRS_RECHNER`). Funktionen ohne Eingang laufen im **Rechnerdienst** ihres Rechners (`Host.Rechner`) und geben über die Leitung hinein wie eine App, mit dem Token der Instanz; das Framework sichert für sie nichts, genau einmal kommt aus der Kennung aus dem Inhalt (Invariante 6). Kein Deploy: der Editor verteilt in der Konfig |
| E16 | Akteur, Client, App | Akteur = `IDarf` + `IHoert` (ohne Art); Client = Record, der nur verkörpert; App = die Software eines Clients (`IApp<Client>`, ein Record ohne Parameter), ihr Vertrag steht an der Leitung, C#-Code nennt sie mit `[assembly: IstApp<X>]`; Hinweise gehen nur an Akteure |

Annahmen (sicherer Default, gelten, solange Tobi nicht widerspricht):

- **A1** Eine Funktion hält nichts fest: genau einmal wirkt eine Kette über den offenen Eingang an ihrem Kopf und die abgeleiteten Command-Ids.
- **A2** Die Zugehörigkeit zu einem Vorgang ist ein fachliches Feld im Event, keine versteckte Korrelation in den Metadaten.
- **A3** Wiederholungsfeste Stores (Klasse 2) schreiben mit der Event-Identität im Schlüssel oder bedingt nach Position.
- **A4** Der Neuaufbau einer Projektion geht über Generationen; Leeren ist der Sonderfall.
- **A5** Eine Instanz mit Zustand rechnet im Cluster auf genau einem Host: dem Rechner, den sie nennt (`Rechner`, ein Rechner des Backends; Pflicht
  im Cluster). Fällt er aus, zieht nichts um, die durablen Eingänge warten. Die Instanz einer Funktion ohne Eingang läuft im Rechnerdienst ihres Rechners.
- **A6** Jeder Cluster-Knoten hat von jeder Instanz einen Graph-Actor `funktionen/<instanz>` mit je Knoten einem Parent; eine Kette bleibt auf dem Rechner, der ihren Kopf annahm; ein
  Eingang geht an den eigenen Knoten, sonst reihum (Gossip).
- **A7** Ein Hinweis trägt eine Kennung, die der Absender vergibt.
- **A8** Eine Reaktion hält ihre Position im Client selbst (der Läufer sichert sie nach den Antworten); einen Zustand im Worker sichert der Worker.

## 10.8 Was bewusst nicht kommt

Kein Geltungsbereich und keine Daten-Rechte je Objekt (E1); der Platz bleibt frei: die `Herkunft` trägt den Akteur, `Decide` darf ihn sehen; ein
Bereich wäre später eine weitere Kopfzeile plus Filter in Verteiler, Reader und Lesen ab Position. Kein Löschen- und Aufbewahren-Konzept (Option:
verschlüsselbare Felder als Typ-Fakt). Keine Schema-Evolution im Editor; `IUpcast` bleibt Backend-Primitive. Kein Dirigent, keine Saga, kein
Builder und keine Kantenliste (die Kanten stehen als `Von` an den Knoten), keine Generics als Verdrahtung, keine Knotenarten, keine Reaktion als eigene Bausteinart (sie ist ein Client, der hört und darf), keine Schleifen im Graphen. Offenes steht in
[13](13-reifegrad-schulden-bewertung.md) §13.0.

## 10.9 Der Editor

Der Editor der Werkbank (`Werkbank/wwwroot/editor/`) ist ein Knoten-Editor; was er zeigt, rechnet der Server in der Sicht
(`GraphExtractor.Kern/Sicht/`, W3), er ordnet nur an und zeichnet.

- **Die Fläche** (`board.sicht.flaeche`, `Sicht.Flaeche.cs`) ordnet nach dem Ablauf, von links nach rechts: Clients (je Client eine Karte auf der Höhe
  seiner Gruppe, darin seine Eingänge in der aktiven Umgebung, s. u.), Client-Ausgang (je Akteur, was er darf),
  Graphen (nur die obersten, mit ihrer Signatur), Aggregate, Projektionen (Projektion und Reader je Store
  gruppiert), Client-Eingang (je Akteur, was er hört, dazu die Antworten auf seine Queries). Ein Akteur steht also zweimal, beide Male unter dem
  Client, der ihn verkörpert (eine Gruppe je Client, links und rechts auf derselben Höhe; ohne Client in der Gruppe „ohne Client“). Hat ein Client
  eine Implementierung, läuft ein Rücklauf-Bogen von seiner Gruppe rechts zu seiner Gruppe links: er reagiert auf, was seine Akteure hören, mit dem,
  was sie dürfen. Die Domänen sind Bänder über Graphen bis Projektionen; das Band eines Graphen sind die Aggregate, an die er schreibt.
- **Nachrichten sind Ports** an den Karten, mit Sorte (Command, Event, Hinweis, Query, Antwort, Frist). Deklariert wird ein Typ am Port seines
  Besitzers (`Sicht.Besitz`).
- **Klick und Doppelklick:** ein Klick auf eine Karte oder einen Port hebt seine Kette bzw. seine Kanten hervor; ein Doppelklick öffnet ihn im
  Modal — Aggregat, Store und Katalog von innen, ein Graph im Katalog-Modal, ein Glied (Decide, Auf, Projektion, Reader, eine Nachricht des Aggregats) in seinem Block gewählt,
  eine Funktion im Katalog-Modal, Akteur und Client (auch der Kopf einer Client-Gruppe und die Client-Karte) im Modal „Akteure und Clients“, alles andere (Instanz, Eingang, Umgebung) als Formular. Ein Panel neben der Fläche gibt es nicht; Brotkrumen führen zurück.
- **Kanten** laufen von Port zu Port und haben eine Art: schreiben, lesen, Kenntnis (ein Event oder Hinweis an den Akteur, der es hört),
  Rücklauf (die Event-Antwort an die Funktion, die den Command gab), liest (eine Lese-Fähigkeit am Store), Reaktion (Gruppe eines Clients rechts → links).
- **Von innen** (Modal): ein Graph zeigt seine Komposition in der Mitte des Katalog-Modals (`board.sicht.komposition`, `Sicht.Komposition.cs`:
  Knoten nach Tiefe, je `[Von]` eine Kante, Köpfe und Ausgänge, Technik und Konfig als Chips; eingesetzt wird aus der Liste links); ein Aggregat
  Commands → Decide → Ergebnisse → Apply → Zustand; ein Store in zwei Bändern Eingang → Auf bzw. Frage → Fähigkeit → Umsetzung, dazu Read-Models
  und Antworten (s. u.). Auch im Modal gibt es kein Panel: ein Klick wählt einen Knoten bzw. ein Glied und hebt seine Kanten hervor, ein
  Doppelklick öffnet ihn (im Graphen: Funktion bzw. Graph in der Mitte); in Aggregat und Store schaltet er stattdessen die Detailstufe.
- **Gesten** sind Änderungen am Board, die der Server als Patch in den Code schreibt (↶ nimmt ihn zurück). Pfeile zieht man nie von Hand —
  überall gilt dieselbe Port-Logik: links die Eingänge, rechts die Ausgänge; „＋“ an einem Port hebt die Ports bzw. Karten hervor, die dort
  angeschlossen werden können, ein Klick verbindet, Esc bricht ab; ✕ an einem Port löst. Je Absicht gibt es genau eine Geste an genau einem Ort:
  Akteure und Clients entstehen, bekommen Rechte und werden gelöscht nur im Modal „Akteure und Clients“ (s. u.); die Fläche zeigt sie nur. Auf der Fläche: Projektion „＋ Event“ (ein Event eines
  Aggregats → `Auf`), „＋ Store“ im Kopf der Spalte Projektionen (Store-Klasse, Bereich, Name). In einem Graphen (Mitte des Katalog-Modals) stehen die Ports eines Funktionsknotens je Auf — sein Eingang, darunter seine
  Ausgänge mit Vielfachheit (1 · 0..1 · 0..n); eine Antwort vom Aggregat hat kein „＋“. „＋“ an einem Eingang hebt die Knoten hervor, die den Typ
  ausgeben (→ `[Von]`), dazu „von außen“ (→ `[Kopf]`), gestrichelt „neue Funktion davor“ (gibt den Typ aus, nimmt eine neue Nachricht von außen);
  „＋“ an einem Ausgang die Knoten, die ihn nehmen (→ `[Von]` am Nehmer), gestrichelt „neue Funktion dahinter“ (nimmt den Typ und steht danach
  in der Mitte) — eine neue Funktion liegt in einem Katalog, der den Typ kennt (eine Anwendung hat keine Funktionen). Am rechten
  je Command ohne Ziel sein Empfänger bzw. „⚠ kein Empfänger“ und „＋“: ein Knoten eines anderen Graphen wird Kopf, oder ein neuer Graph entsteht mit
  einem Kopf dafür (Verbindung). Links im Katalog-Modal setzt „＋“ neben einer Funktion bzw. einem Graphen sie als Knoten ein (ein Graph als Schachtel) — gezogen
  wird nicht. „＋ Technik/Konfig“ am Knoten (Konstruktor), Klick auf eine Kante (verlierbar, lösen), ✕ am Knoten: aus dem Graphen bzw. samt
  Funktion, wenn sie sonst in keinem Knoten steht. Ein Doppelklick auf einen Knoten zeigt ihn in der Mitte (Funktion bzw. Graph).
- **Übersetzungen und Eingänge:** eine Übersetzung entsteht **auf der Fläche**: ein Klick auf eine Nachricht am Ausgang eines Graphen (auch ein
  Zwischenstand) hebt die Commands an den Eingängen der Aggregate hervor, ein Klick auf einen davon legt die Übersetzung an — ein neuer Knoten
  in der Spalte Übersetzungen, ohne Kopf (die Klasse `{Nachricht}_{Command}_{n}`; gleich zugeordnet: gleiche Namen und die Id des Ziels, wenn genau
  ein Feld passt).
  Ein Doppelklick auf den Knoten öffnet die Verknüpfung der Felder: links die Felder der Quelle, rechts die Parameter des Ziels mit ihrer Regel („=“
  gleicher Name, „⇐“ anderer Name, „∅“ Standardwert, „⚠“ offen — dann baut die Klasse nicht); „＋“ an einem Ziel hebt die passenden Felder hervor
  (der Server rechnet sie), ein Klick verknüpft (der Server schreibt `Translate()` neu), ✕ löst es. Am Eingang eines Graphen „＋ Eingang“: ein
  Client — eine neue bzw. vorhandene Nachricht der Domäne, die eine Kopf-Übersetzung in den Eingang macht (die neue Nachricht
  bekommt dessen Felder); wer sie bzw. den Eingang direkt hineingibt (`IDarf`), legt man im Modal „Akteure und Clients“ fest. „＋“ an einem
  Ausgang bietet gestrichelt „↦ ▣ Command an …“: ein vorhandener Command oder ein neuer samt Decide, Event und Apply; die Übersetzung dazwischen nennt
  die Id des Ziels ausdrücklich, wenn genau ein Feld in Frage kommt. Der Server legt jede neue Übersetzung nach
  `<Wurzel>.Uebersetzungen/<Bereich>/Uebersetzungen.cs` (Bereich der Domäne), nie in die Domäne. Unter den Ergebnissen eines Decide steht kein
  Command. Der Picker der Fläche legt einen Graphen nur mit erstem Knoten an — in einem Katalog (dem seines ersten Knotens, sonst dem ersten genutzten
  ); er öffnet sich danach.
- **Rechner und Instanzen** (Fläche, Konfig; `flaeche.rechner`, `Sicht.Rechner.cs`, `Sicht.Clients.cs`, Regeln
  `Abstractions/Umgebung/Rechnerregeln.cs`): was es gibt, ist Code (Akteur, Client, App, Funktion, Übersetzung), was wo läuft, ist Konfig der
  Umgebung (auf der Fläche). Ganz links die Spalte **Rechner**: je Rechner des Pools der aktiven Umgebung eine Karte — Name, Adresse (wenn sie vom
  Namen abweicht), „Backend“, ✎ ändert die Adresse, ✕ nimmt ihn aus dem Pool (gesperrt, solange ihn etwas nennt; der Tooltip sagt, was); „＋“ im
  Spaltenkopf fragt Name, dann Adresse. In der Karte je **App-Instanz** auf dem Rechner (`apps/<instanz>.json`) eine Zeile „📦 Instanz · App :Port“;
  von ihr läuft eine Kante zur Karte des Clients, den die App umsetzt. Darunter je **Instanz einer Funktion ohne Eingang** (`funktionen/<instanz>.json`)
  eine Zeile „ƒ linie1 · Dateiwaechter“, „für 👤 Akteur“ (aus dem Token; ohne Übersetzung „noch kein Akteur“), je Meldung ein **Ausgangsport**
  („▸ DateiGefunden ↦ LiesBild“, ohne Übersetzung „＋ ↦“) und die ersten Werte. Vom Ausgangsport läuft eine Kante zum Eingang der Übersetzung, die die
  Meldung nimmt (durch die Lücke über ihrem Band) — nie direkt zu einem Kopf: eine Meldung ist kein Command. Ein **Klick auf den Ausgangsport** hebt
  die Commands hervor, in die sie noch nicht übersetzt wird (an Aggregaten und an Köpfen von Graphen, `anschluss["uebersetzen|<Meldung>"]`); ein Klick
  darauf legt die Übersetzung an (Felder gleichen Namens zugeordnet; die Felder einer Meldung des Frameworks liefert der Server an ihrer Funktion,
  `ohneEingang[].meldungen`). Daneben die Spalte **Clients** (je `IClient` eine Karte mit seinen Apps und, wenn er reagiert, „↻ reagiert: Klasse“) mit
  je verkörpertem Akteur einer Kante zu dessen Karte; die Akteure stehen ohne Gruppe, je Akteur eine Zeile (links darf, rechts hört). Befunde rechnet
  der Server wie der Start (`FunktionsInstanzen.Aus`, `Rechnerregeln`): die App bzw. die Funktion gibt es, Token vorhanden (bei einer App mit einem
  Akteur des Clients), Rechner im Pool, Port je Rechner einmal und nicht der des Hosts, je Meldung eine Übersetzung, ein Akteur des Tokens, der darf,
  was sie gibt, eine Annahme mit Port und eindeutigem Pfad, nur Werte der Konfig der Funktion — ⚠ an der Zeile. **„＋ App“** an einer Rechner-Karte
  wählt eine App (aus dem Code), fragt den Namen der Instanz und den Port (leer = keiner), schreibt `{App, Rechner, Port}` und öffnet ihr Formular;
  **Doppelklick** auf eine App-Instanz öffnet es: App fest (Klick öffnet sie im Modal), Rechner aus dem Pool, Port, Token (aus `Identitaeten`),
  Dateien, Start (Projekt, Skript, Python). **„＋ Instanz“** wählt eine Funktion ohne Eingang (aus dem Code, auch die des Frameworks), fragt den Namen
  und das Token und schreibt `{Funktion, Rechner, Token}`; danach stehen ihre Werte offen. **✎** an der Zeile (oder Doppelklick, oder Klick auf ihre
  Kante) zeigt die Werte in der Zeile: Token, bei einer Annahme der Port, je Technik mit mehreren Umsetzungen die Wahl und die Felder ihrer
  Konfig-Records (Schema vom Server: `/api/werkbank/funktionsschema`); jede Änderung ist sofort eine Geste an der Datei. Speichern und ✕ sind Gesten
  an der Datei der Instanz (`/api/werkbank/app/…` bzw. `/api/werkbank/funktion/<umgebung>/<instanz>`, Felder in fester Reihenfolge, ↶). Im
  Host-Rahmen steht je App-Instanz eine Karte „📦“ mit demselben Formular. Die Karte **Backend** über Graphen bis Projektionen nennt seine Rechner
  und, was daraus folgt (ein Rechner = Einzelknoten, mehrere = Consul); ⊕ nimmt einen Rechner des Pools dazu, ✕ an einem nimmt ihn heraus (den
  letzten nicht; nicht, solange eine Instanz auf ihm läuft). Der Chip einer Instanz am Graphen zeigt ihren Rechner („🖥 überall“ bzw. den Namen, ⚠ mit
  Befund); im Formular der Instanz wählt man ihn aus den Rechnern des Backends. Pool und Backend sind Gesten an `umgebung.json`
  (`/api/werkbank/rechner/<umgebung>/<name>`, `/api/werkbank/backend/<umgebung>`, ↶). Beim Durchspielen startet der Reiter „▶ Apps“ die
  App-Instanzen mit `Start` auf einem Rechner dieser Maschine (`CQRS_UMGEBUNG`, `CQRS_APP`, `CQRS_RECHNER`, Token und gRPC-Adresse gesetzt); ⟳
  startet nach dem Host je Rechner dieser Maschine mit Funktions-Instanzen den Rechnerdienst (Zeile „🖥 Rechnerdienst“ im selben Reiter, mit Log);
  „Datei ablegen“ legt eine Datei in den Pfad einer Dateiwächter-Instanz (`/api/werkbank/eingaenge/<instanz>/datei`).
- **Akteure und Clients** (Modal, `board.sicht.akteure`, `Sicht.Akteure.cs`): links die Liste — „＋ Akteur“ (`record X : IAkteur`) und „＋ Client“
  (`record X : IClient`) sind der einzige Weg, sie anzulegen —, in der Mitte das Gewählte mit derselben Mechanik wie Aggregat, Store und Katalog
  (`innenZeige`). Ein **Akteur** in vier Spalten Herkunft · hört · darf · Ziel, ein Band je Gegenüber auf der Fläche (wohin seine Nachrichten gehen,
  woher kommt, was er hört: Aggregat, Graph, Übersetzung, Reader); „＋“ im Spaltenkopf „hört“ bzw. „darf“ zeigt gestrichelt, was die Grammatik dort
  erlaubt und er noch nicht hat (ein Klick schreibt `IHoert<T>` bzw. `IDarf<T>`), ✕ am Port nimmt es heraus; im Kopf die Clients, die ihn verkörpern,
  und ✕ (löscht ihn, samt `IVerkoerpert` an den Clients). In der Spalte Herkunft steht, woher kommt, was er darf (die Instanzen der Funktionen ohne
  Eingang stehen auf der Fläche). Werte gibt es im Modal nicht. Ein **Client** in vier Spalten hört · Reaktion · sendet · Ziel, ein Band je verkörpertem
  Akteur (✕ am Band: nicht mehr verkörpern); die Reaktion ist die Methode seiner Implementierung je gehörtem Fakt (Stand, ✎ Code, 🤖 Prompt — Platz
  `zusage|Client|Event@Klasse`); im Kopf „＋ verkörpert“ (links leuchten die Akteure, ein Klick schreibt `IVerkoerpert<A>`), seine Implementierungen
  bzw. „＋ 🐍 Implementierung“, den Hinweis „Eingänge: auf der Fläche“, seine Apps und „＋ App“ und ✕. Eine **App** (das Modal heißt „Akteure, Clients
  und Apps“; links eingerückt unter ihrem Client) zeigt die Commands, die ihr Client sendet — alle setzt die App selbst um (`board.sicht.akteure.apps`).
  Neue Nachrichten entstehen hier nicht — sie gehören einem Aggregat bzw. Katalog.
- **Was passt und wo etwas verwendet wird, rechnet der Server** — der Editor schlägt in Fläche, Aggregat und Store nur nach (W3):
  `board.sicht.flaeche.anschluss` nennt je „＋“ der Fläche (`event|Projektion`, `uebersetzen|Typ`) die Ports,
  die die Grammatik dort erlaubt und die noch frei sind; ✕ steht an einem Port, den der Server `loesbar` nennt. `board.sicht.innen`
  (`Sicht.Innen.cs`) trägt je Typ seine Verwendungen (Art, Aggregat bzw. Besitzer, Karte der Stelle, `erzeugt`) — daraus Löschplan, „hat schon
  einen Erzeuger“ und „unverbunden“ —, je Decide die möglichen Ergebnisse und Fristen, je Frage eines Aggregats die möglichen Antworten, je Auf
  bzw. Frage eines Readers die Fähigkeiten derselben Richtung und die Antworten und je Fähigkeit die Read-Models ihrer Signatur. Wer einen Command
  schickt, steht in `board.sicht.partner`; `komposition[…].offen` nennt die Ausgänge eines Graphen ohne Empfänger, `komposition[…].geben` je Kopf, wer
  ihn gibt (Akteure; Übersetzungen aus Meldungen mit den Funktionen ohne Eingang, die sie melden). Regeln als Daten kommen aus der Grammatik (`rahmen.grammatik`): die Store-Klassen (Herkunft in
  Schreib-Fähigkeiten, `[MindestensEinmal]`), die Grenzen eines Bündels (`Abstractions.Buendelgrenzen`) und das Muster eines Typnamens.
  Namen schlägt der Editor nicht vor: das Feld beginnt leer.
- **Zoom:** in jedem Modal mit ＋/−/0 (auch mit Strg/⌘), Strg/⌘ + Mausrad bzw. Zwei-Finger-Zoom und der Anzeige im Kopf; auf der Fläche ebenso
  mit ＋/−/0 und dem Mausrad.
- **Im Aggregat** (von innen) hat jede Karte drei Detailstufen: nur Kopf · Kopf mit Ports (Standard) · Bearbeiten. Ein Doppelklick schaltet
  Kopf ⇄ Ports (die Kanten hängen dann am Kopf; „▭ alle nur Kopf“ im Modalkopf für alle), ✎ im Kopf öffnet und schließt das Bearbeiten (Name,
  Felder mit Typ, „erzeugt das Aggregat“, Event ⇄ Hinweis, Rumpf) — ein eigenes Formular gibt es hier nicht mehr. Ein Klick hebt die Kette der
  Karte hervor (was vor ihr und nach ihr kommt), alles andere tritt zurück.
- **Löschen** (Aggregat und Store von innen): jede Karte, die man im Modal anlegen kann, hat im Kopf neben ✎ ein ✕. Ein Klick fragt nach und
  nennt, was mitgeht — im Aggregat ein Record mit seinem Decide, seinem Platz in den Ergebnissen, seinem Apply bzw. seiner Frage (ein Decide löscht
  seinen Command, ein Apply nur sich); im Store ein Auf samt Bündel-Karte (mit dem letzten Auf die Projektion), eine Frage samt Query, eine
  Fähigkeit samt Umsetzung (wer sie nimmt, lässt sie los), ein Read-Model, eine Antwort; immer dazu `IDarf`/`IHoert` der Akteure. Wird es
  außerhalb noch verwendet (Projektion, Reader, Funktion, Übersetzung, ein anderes Aggregat, ein Feld; ein Read-Model in der Signatur einer Fähigkeit), ist ✕
  gesperrt und nennt die Stellen. Was der Server nicht löschen konnte und welche Fehler der Build danach neu meldet, kommt als Meldung; die
  Befunde stehen zudem an ihrer Karte. Zustand und Fragen-Karte gehören dem Aggregat (Felder haben ihr eigenes ✕), Events im Store dem Aggregat.
  Ein Decide steht neben seinem Command, ein Apply neben seinem Event (1:1, oben bündig). „⇅“ im Kopf der Spalte Commands bzw. Ergebnisse
  wählt, welche Seite führt und wonach sie steht (in der Ansicht gemerkt): neu (das Neueste oben), A–Z oder Eingänge (wenige zuerst, so steht
  Unverbundenes oben; bei Gleichstand das Neueste zuerst); die andere Seite folgt ihren Kanten, Unverbundenes darunter. Der Zeitstempel entsteht beim Anlegen im Editor und steht nur in der Ansicht (`angelegt`); was keinen hat, zählt
  nach seiner Stelle im Modell, älter als alles Gestempelte.
- **Im Aggregat anlegen und verbinden:** jede Karte hat links ihre Eingänge und rechts ihre Ausgänge als Ports, die Kanten laufen von Port zu Port.
  Pfeile setzt man nie von Hand: „＋“ an einem Port (am Decide „＋ Ergebnis“, am Ergebnis „＋ Decide“, an der Frage „＋ Antwort“, an der Antwort
  „＋ Frage“) hebt nur die Karten hervor, die dort angeschlossen werden können; alles andere tritt zurück. Dazu stehen gestrichelt in ihrer
  Spalte, was neu entstehen kann (Event, Hinweis, Frist auf einen eigenen Command, Antwort, Command mit Decide, Query) und
  Events bzw. Hinweise ohne Erzeuger von außerhalb des Bilds. Ein Klick verbindet bzw. legt an, Esc oder ein zweiter Klick auf „＋“ bricht ab.
  „＋ Apply“ am Event und „＋ Decide“ an einem eigenen Command ohne Decide legen direkt an; ✕ an einem Port löst. Wird ein Event Ergebnis eines
  Decides oder entsteht es frei unter „Ergebnisse“, kommt sein Apply gleich mit (CQRS079); ein Command an das Aggregat
  entsteht immer mit seinem Decide. Jedes Glied lässt sich
  über die Spaltenköpfe anlegen: Commands (Command mit Decide, Query mit Frage und Antwort),
  Ergebnisse (Event, Hinweis, Antwort — sofort Code, ohne Zuordnung; angeschlossen wird später über „＋ Decide“ bzw.
  „＋ Frage“), Zustand (Feld); Decide und Apply haben keinen eigenen Knopf, sie kommen 1:1 mit Command bzw. Event. Was im Aggregat entsteht, liegt bei seiner Schreibseite (`Record.AmAggregat`,
  `Strukturort`), auch eine Antwort, die noch niemand nimmt — so muss beim Anschließen nichts umziehen; bis dahin meldet
  die Lage-Prüfung sie (CQRS098, Unfertiges baut nicht). Im Modal steht eine Nachricht „unverbunden“, solange sie im Namespace des Aggregats
  liegt und weder erzeugt wird noch eine Frage beantwortet. Neues Decide und Apply bekommen einen
  Platzhalter-Rumpf, eine neue Frage ebenso; der Rückgabetyp einer Frage folgt ihren Antworten (Scaffolder bzw. Abgleich der Decider-Datei).
- **Im Store** (von innen) gilt dieselbe Mechanik wie im Aggregat (`innenZeige`: Detailstufen, ✎, Ports mit ＋, gestrichelte Karten,
  „unverbunden“, Zeitstempel, ⇅ in Eingänge und Fähigkeiten), in zwei Bändern: Schreiben (Event · Auf, Schreib-Fähigkeit · Umsetzung) und Lesen
  (Query · Frage, Lese-Fähigkeit · Umsetzung, Antworten); die Read-Models stehen über beide Bänder. Gebunden ist nur, was die Regeln binden
  (Event ↔ Auf, Query ↔ Frage, Fähigkeit ↔ Umsetzung); die Fähigkeit wählt man am Port des Auf bzw. der Frage — eine vorhandene oder gestrichelt
  eine neue samt Umsetzung (Name I + Methode ohne Async, Parameter vorgeschlagen: die Id des Aggregats bzw. der Query, bei Klasse 2 die
  `Herkunft`). Events stammen aus dem Aggregat und sind hier fix: kein ✎, „▣“ öffnet ihr Aggregat; „＋ Auf für ein Event“ bietet nur Events an,
  die die Projektion noch nicht hört. Eine Query entsteht mit Frage und Antwort. Projektion bzw. Reader entstehen mit dem ersten Auf bzw. der
  ersten Query (Name nach dem Store); hat der Store mehrere, fragt das Anlegen. Hat der Store ein **Bündel** (§10.3.2), steht zwischen beiden das
  Band **Bündeln**: links die Bündel-Karte (⋈, ihre Events als Ports, 🔑 der Schlüssel samt Herkunft je Event, ✎ wählt `[Ueber<T>]`), dahinter Auf,
  Fähigkeit, Umsetzung wie beim Schreiben. „＋ Bündel aus Events“ im Kopf der Eingänge legt eins aus zwei Events an, „＋ Event“ an der Karte nimmt
  weitere hinein, ✕ am Port eines nimmt es heraus (mindestens zwei bleiben); der Eingang heißt danach `Buendel<…>` und „C# schreiben“ schreibt die
  bestehende Methode um. Ein Read-Model entsteht als eigenes Dokument eines Aggregats
  (`Id<T> Id`, `partial`), Zeile eines Streams oder geteilt; bei Klasse 1 trägt der Abgleich es in die Dokument-Typen der Umsetzung ein
  (`base(store, typeof(…))`, `Storeklassen.Dokumente`). Kanten zu Read-Models gibt es nur aus der Signatur einer Fähigkeit. Eine Frage eines
  Readers, der zu einem anderen Store gehört, steht leise mit „gehört zu …“. Ein neuer Store wählt seine Klasse; die Umsetzung erbt die Basis
  aus `Storeklassen` (`MartenStore`, `DateiZiel`, `DateiSink`), bei Klasse 3 trägt die Projektion `[MindestensEinmal]`. Entfernen: ✕ Auf bzw.
  Frage an seiner Methode (die letzte nimmt die Klasse mit), ✕ Fähigkeit samt Schnittstelle, Umsetzung und Platz im Bündel, wenn sie niemand nimmt.
- **Kataloge — ein Modal** (docs/10 §10.9): „📚 Kataloge“ in der Kopfleiste öffnet das Katalog-Modal; jede Funktion und jeder Graph eines
  Katalogs öffnen sich dort (Doppelklick auf der Fläche, auf einen Knoten im Graphen) — ein eigenes Funktions- oder Graph-Modal gibt es nicht. Ein Katalog ist eine
  geschlossene Einheit, jede seiner Funktionen sieht alle seine Nachrichten. **Oben** ein Dropdown mit dem Katalog, darin „＋ neuer Katalog“ (ein eigenes
  Projekt `<Name>.Katalog`). **Ein Modal, kein Springen:** links die Auswahl — die Funktionen und Graphen des Katalogs, „＋ Funktion“, „＋ Graph“ —,
  in der Mitte genau das Gewählte. **Eine Funktion steht von innen wie Aggregat und Store** (dieselbe Innenansicht: Karten mit Ports, Kanten, ＋ am
  Port, ✎ an der Karte, ✕ mit Löschplan): waagerecht das Band mit den Spalten **Eingänge · Auf · Ausgänge · Liest**, senkrecht darüber
  ihre **Abhängigkeiten** — je Technik im Konstruktor ein eigener Stapel, nebeneinander: unten die Schnittstelle (Methoden mit Signatur, ✕ nimmt eine
  heraus, „＋ Methode“ fragt eine Zeile C#, „＋ Umsetzung ▲“), darüber ihre Umsetzungen (je Methode ihr Stand: geschrieben, leer, fehlt; ✎ öffnet
  je Methode den Rumpf, dazu „＋ braucht“ und wo sie gewählt ist), darüber, was eine Umsetzung selbst nimmt — ab der dritten Ebene zu, bis man es an
  der Umsetzung aufklappt („▲ braucht …“). Wer braucht, steht unten, wer liefert, darüber; die Kanten laufen senkrecht, die Schnittstelle geht in
  jedes Auf. „＋ Abhängigkeit“ neben den Stapeln nimmt eine vorhandene oder neue Technik in den Konstruktor, ✕ an der Schnittstelle nimmt sie heraus
  (die Technik bleibt im Katalog). Lese-Fähigkeiten und alles der Anwendung (Stores, Projektionen) stehen hier nicht: eine Lese-Fähigkeit ist ein
  Port „liest …“ am Auf. Was die Stapel zeigen, rechnet der Server (`board.sicht.technik`, `Sicht.Technik.cs`). Im Kopf die Funktion, was ihr Konstruktor außer Technik nimmt (Chips: Konfig,
  Zustand, Logger; ✕ nimmt es heraus, „＋ braucht“ fügt hinzu), „＋ Eingang“ (ein weiteres `Auf`), die Graphen, in denen sie steht, und ✕ (nur,
  wenn sie in keinem Graphen steht). An jeder Nachricht steht, wer sie im Katalog sonst gibt bzw. nimmt — bei den Eingängen „← ƒ …“, „vom
  Framework“ bzw. „von außen“, bei den Ausgängen „→ ƒ …“ bzw. „verlässt den Katalog“. Die **Auf-Karte** hat links ihren Eingang,
  rechts ihre Ausgänge (✕ löst, „＋ Ausgang“) und was sie liest (✕, „＋ liest“: die Lese-Fähigkeiten des Katalogs, s. u.);
  ✎ öffnet, wie viele herauskommen („genau eins“ bzw. bei mehreren „einer davon“ folgt aus der Zahl der Ausgänge, ein Klick schaltet „keiner bis
  viele“, den Strom), „asynchron“, „Herkunft“ und den **Rumpf** über dasselbe Werkzeug wie Decide, Apply, Handhabung und Store-Fähigkeit (ein Modell
  für jeden Code-Teil): der Ausschnitt aus der Datei, „✎“ als Code („✓ Speichern“, ⌘S, ersetzt genau diesen Bereich als Geste) oder „🤖“ als
  Auftrag (`claude -p` füllt bzw. passt an, geprüft im warmen Workspace, geprüft sofort in der Datei, sonst Vorschlag ✓/✗; ↶ nimmt die Übernahme
  zurück). Der Platz eines Funktions-Rumpfs heißt `funktion|<Klasse>|<Eingang>` (bei einer Funktion ohne Eingang `…|Auf`, bei einer Technik
  `funktion|<Umsetzung>|<Methode>`); der Prompt trägt Signatur, Vertrag, Konstruktor-Typen, die Knoten in Graphen samt Kanten und den Rumpf der
  genommenen Technik. Eine **Funktion ohne Eingang** steht in der Liste wie jede Funktion (mit der Marke „ohne Eingang“) und im selben Band: Eingänge „keiner — rechnet von selbst“, ihr `Auf(CancellationToken)` mit Rumpf hinter ✎, je Meldung ein Ausgang (✕, „＋ Ausgang“: die Meldungen des Katalogs, gestrichelt „＋ neue Meldung“); im Kopf statt der Graphen, für wen sie hineingibt und wo ihre Instanzen laufen. Sie ist nie Knoten eines Graphen; eine Funktion mit Eingang gibt nie eine Meldung aus. Eine Nachricht: ✎ für Name, Felder und
  Command ⇄ Hinweis, ✕ löscht, solange sie nirgends verwendet wird. **Verbunden wird über ＋:** „＋ Ausgang“ bzw. „＋ Eingang“ hebt die Karten
  hervor, die passen (als Eingang ein Command des Katalogs, den die Funktion weder nimmt noch ausgibt; als Ausgang ein Command
  oder Hinweis, den das Auf noch nicht ausgibt und die Funktion nicht nimmt), gestrichelt steht, was passt, aber nicht im Bild ist, und je Art
  „＋ neuer …“ (eine Nachricht entsteht so immer schon verbunden); ein Klick verbindet, Esc bricht ab, nach einem Eingang ist gleich sein Ausgang
  dran. „＋“ im Kopf der Spalten Eingänge bzw. Ausgänge startet dieselbe Wahl. „＋ Funktion“ fragt erst „mit Eingang“ oder „ohne Eingang“, dann den Namen. Mit Eingang entsteht die Klasse ohne `Auf` und
  baut erst mit einem Eingang (W1; ihre Karte „noch ohne Eingang“ hat ＋ am Port, die Wahl des Eingangs läuft gleich); ohne Eingang entsteht sie mit
  einem `Auf(CancellationToken)` als Stub, und die Wahl ihrer Meldung läuft gleich (die Signatur folgt jeder Änderung der Ausgänge). Ein gewählter **Graph** steht
  an derselben Stelle in der Mitte: seine Leinwand (s. Gesten oben); links setzt „＋“ neben einer Funktion bzw. einem Graphen sie als Knoten ein. Ein Katalog hat keine
  **Bereiche** (docs/07 §7.3): alles Neue liegt flach in ihm, im Namespace `<Name>.Katalog` (der Server legt es so ab, `Strukturort.Flach`). Welche
  Kataloge ein Katalog nutzt, steht im Rahmen (`Rahmen.KatalogNutzt`, aus seiner Projektdatei). **Alles, was das Modal zeigt, rechnet der Server**
  (`board.sicht.kataloge`, `Sicht.Kataloge.cs`): je Katalog seine Nachrichten mit „gibt“/„nimmt“, seine Funktionen ohne Eingang mit ihren Meldungen (und für wen sie hineingeben), seine Funktionen mit
  Konstruktor-Chips, Graphen und den passenden Ein- und Ausgängen (Grammatik: Konsum bzw. Erzeugung einer Funktion, kein Kreis an einem Knoten),
  dazu die Arten von Nachrichten, die ein Katalog hält (Projektstruktur × Grammatik — sie geben die Gruppen rechts und ihr „＋“); was im Graphen
  aneinander passt, steht in `komposition[…].flach.passt`, was Technik ist, in `baukasten.technik`. Der Editor schlägt nur nach; einen Katalog, der Nachrichten mehrerer Kataloge
  hält, legt man an wie jeden anderen — eine Sonderrolle hat keiner.
- **Graphen im Katalog** (Stufe 2): „＋ Graph“ im Katalog-Modal fragt Name und erste Funktion (neu, aus diesem oder einem anderen Katalog, oder ein
  Graph als Schachtel); der Graph entsteht im Katalog seiner ersten Funktion mit ihr als `[Kopf]`, baut sofort und steht danach in der Mitte des
  Katalog-Modals (eine neue erste Funktion steht zuerst selbst dort, ihr Eingang ist zu wählen). Im Graphen bietet „＋“ an einem Output gestrichelt jede Funktion aller Kataloge, deren Input genau dieser Command ist („ƒ X einsetzen“ →
  `[Von]` am neuen Knoten), und „neue Funktion mit diesem Input“ (sie steht danach in der Mitte); „＋“ an einem Input spiegelbildlich die
  Funktionen, die ihn ausgeben (der neue Knoten nimmt von außen: `[Kopf]`), und „neue Funktion davor“. Eine Funktion aus einem anderen Katalog setzt
  die Projektreferenz mit. **Alles liegt auf einer Ebene:** steht ein Graph als Knoten in einem anderen, zeigt die Mitte seine Knoten
  aufgefaltet im selben Bild (Pfad `Teil.Knoten`), umrahmt mit seinem Namen (Doppelklick auf den Rahmen: der Teilgraph für sich in der Mitte); die Sicht liefert
  das als `komposition[…].flach`, jeder Knoten mit dem Graphen, dem er gehört — eine Geste trifft dessen Record. Ein Graph im Katalog hat keinen
  Eingang (Client), kein „↦ ▣ Command an …“, keinen Empfänger am rechten Rand
  und keine Instanzen; rechts stehen seine **Outputs** (die Signatur). Er ist eine Blaupause:
  CQRS116 zählt seine Köpfe und Ausgänge erst dort, wo er als Knoten eines Graphen der Anwendung steht.
- **Graph an eine Domäne binden:** im Kopf jedes Domänen-Bands der Fläche steht „＋ Graph“ (über der Spalte Graphen). Er bietet die Graphen der
  Kataloge an, dann einen ihrer Ausgänge und den Command an ein Aggregat dieser Domäne — es entsteht eine **Übersetzung**, kein Knoten und kein
  Graph der Anwendung (docs/04 §4.4). Ein Graph eines Katalogs steht auf der Fläche, sobald er läuft (eine Übersetzung oder ein Akteur bindet ihn),
  im Band „📚 <Katalog>“ — er gehört keiner Domäne. Er steht **aufgeklappt** (▾/▸ klappt ihn zu, gemerkt in der Ansicht): oben sein Eingang (die
  Nachricht eines Clients samt den Akteuren, die sie dürfen, bzw. „⚠ kein Akteur“, dazu die Übersetzungen aus Meldungen von Funktionen ohne Eingang; sonst „offen“) mit „＋ Eingang“, darunter **der
  ganze Graph**: seine Knoten auf einer Ebene nebeneinander nach ihrer Tiefe (Teilgraphen aufgefaltet), je Knoten und Auf der Eingang und **jeder
  Fall seines Outputs als Port** (mit Vielfachheit), die Kanten dazwischen. An **jedem** Command-Port — auch an einem Zwischenschritt, der im Graphen
  weiterläuft — dockt „＋ ↦“ eine Übersetzung an (orange, solange ein Ausgang keinen Empfänger hat, CQRS120); „↦ n“ zählt, was schon andockt. Die
  Übersetzung nimmt nach dem Typ jede solche Nachricht, aus jeder Instanz. **Übersetzungen stehen in ihrer eigenen Spalte** zwischen Graphen und
  Aggregaten, im Band ihrer Domäne: je Übersetzung eine Karte `↦ <Name>`, `TEin` links (Kante vom Port des Graphen bzw. vom Akteur), `TAus` rechts
  (Kante zum Command bzw. zum Kopf eines Graphen), dazu „✓ alle Felder zugeordnet“ bzw. „⚠ n offen“; Doppelklick öffnet die Feldzuordnung, ✕ an der
  Karte entfernt sie. Doppelklick auf einen Graphen oder eine Funktion öffnet sie im Katalog-Modal. Im Aggregat-Modal steht an jedem
  Command „＋ wer schickt ihn“: die offenen Ausgänge laufender Graphen (ein Klick übersetzt in den Command) und „＋ Graph an … binden“.
- **Lesen in einer Funktion** über eine Lese-Fähigkeit des Katalogs (`: IReadStore` im Katalog, umgesetzt von einem Store im Speicher der Anwendung,
  CQRS124): im Katalog-Modal „liest …“ am Auf an- und abwählen; „＋ neue Lese-Fähigkeit …“ fragt Interface, Methode (`Task<int> ZaehleAsync(Guid paar)`)
  und die Domäne des Stores — es entstehen das Interface im Katalog der Funktion, der Parameter am Auf und der Store
  `<Wurzel>.Infrastructure/<Bereich>/<Name>.cs` mit Stub; der Speicher bekommt die Referenz auf den Katalog. Eine Funktion im Katalog kennt keine
  Domäne: kein Command an ein Aggregat (dafür gibt es die Übersetzung). Neue Zustandsklassen legt das Modal noch nicht an.
- `--check` prüft die Fläche mit (Kanten an vorhandenen Ports, je Typ höchstens ein deklarierender Port).
