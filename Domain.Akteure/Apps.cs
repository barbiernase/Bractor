using Abstractions;

namespace Domain.Akteure;

// Die APPS — die konkrete Software, die einen Client umsetzt (docs/konzept-akteure.md §4, docs/10 E18): je App ihr Vertrag an der Leitung,
// gegen den verbindlich entwickelt wird: was die Akteure ihres Clients hineingeben und hören. Wo eine App läuft, sagt die Umgebung. Was ohne Software
// von draußen hineinkommt (eine Datei, ein Takt), ist keine App, sondern die Instanz einer Funktion ohne Eingang (umgebungen/<name>/funktionen/). Daraus generiert: GeneratedAppVertraege (Server), je App eine Python-Basis
// (domain_client/generated/vertraege.py), das Blazor-Wiring ([assembly: IstApp<…>]).

/// <summary>Der Blazor-Arbeitsplatz (<c>Host.Blazor</c> + <c>Domain.Client.Modules.Blazor</c>): alles, was seine vier Akteure tun, über die App.</summary>
public sealed record ArbeitsplatzApp : IApp<Arbeitsplatz>;

/// <summary>Der Python-Klassifizierer (<c>classifier.py</c>, <c>run_stub.py</c>): beurteilt komplette Bildpaare mit dem aktiven Modell.</summary>
public sealed record KlassifikationsApp : IApp<KlassifikationsWorker>;

/// <summary>Das Python-Training (<c>training_worker.py</c>, <c>run_train_stub.py</c>) auf einer eingefrorenen Datensatz-Version.</summary>
public sealed record TrainingsApp : IApp<TrainingsWorker>;

/// <summary>Der .NET-Worker der Reaktionen (<c>Domain.Client.Worker</c>): Datensatzpfleger und Teilmelder.</summary>
public sealed record ReaktionsApp : IApp<ReaktionsWorker>;
