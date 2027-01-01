using System.Text.Json.Nodes;
using Verhalten.Tests.Geruest;

namespace Verhalten.Tests;

/// <summary>
/// Die Mitschrift eines Testlaufs (Infrastructure/Testlauf): ein echter Host mit eigener Datenbank, Commands von außen, danach nur noch die Aufzeichnung. Geprüft wird,
/// was der Debugger des Bractor-editors braucht: jede Ursache vor ihrer Wirkung, der Stand am Eingang und am Ausgang, Ablehnungen, Wiederholungen, Fristen, die Zeilen der Projektionen, Frage und Antwort.
/// </summary>
[Trait("Kategorie", "Mitschrift")]
public class MitschriftTests
{
    [Fact(Timeout = 180_000)]
    public async Task Decide_und_Apply_stehen_vollstaendig_mit_Stand_in_der_Aufzeichnung()
    {
        var u = await Testumgebung.NeuAsync(Anwendung.Beispiel, "testlauf-probe", mitschrift: true);
        JsonArray alleNachrichten, alleSchritte;
        var lauf = Guid.NewGuid();
        await using (var host = await Hostlauf.StarteAsync(u, mitReaktionen: false))
        {
            using var ein = new JsonEingang(host);
            JsonObject D(params (string, JsonNode)[] f) { var o = new JsonObject { ["AggregateId"] = lauf.ToString() }; foreach (var (k, v) in f) o[k] = v; return o; }
            await ein.MussAsync("StarteTraining", D(("DatensatzId", Guid.NewGuid().ToString()), ("DatensatzVersion", 1), ("Hyperparameter",
                new JsonObject { ["Epochen"] = 2, ["LernRate"] = 0.001, ["BatchGroesse"] = 8, ["Architektur"] = "resnet18", ["Seed"] = 1 })), Testumgebung.TokenKiOperator);
            var beginn = Guid.NewGuid();
            await ein.MussAsync("MeldeTrainingBegonnen", D(), Testumgebung.TokenTrainingssystem, beginn);
            await ein.CommandAsync("MeldeTrainingBegonnen", D(), Testumgebung.TokenTrainingssystem, beginn);            // dieselbe Nachricht noch einmal
            await ein.MussAsync("MeldeTrainingGescheitert", D(("Grund", "Speicher voll")), Testumgebung.TokenTrainingssystem);
            var nein = await ein.CommandAsync("MeldeTrainingGescheitert", D(("Grund", "noch einmal")), Testumgebung.TokenTrainingssystem);
            Assert.False(nein.Ok);
            await Task.Delay(1_500);                  // die Projektion hört hinterher
            await ein.QueryAsync("HoleTrainingslauf", new() { ["TrainingslaufId"] = lauf.ToString() }, Testumgebung.TokenKiOperator);
            using var http = new HttpClient();
            var a = JsonNode.Parse(await http.GetStringAsync($"http://localhost:{host.EinblickPort}/einblick/aufzeichnung"))!;
            alleNachrichten = a["nachrichten"]!.AsArray();
            alleSchritte = a["schritte"]!.AsArray();
            await File.WriteAllTextAsync(Path.Combine(u.Verzeichnis, "aufzeichnung.json"), a.ToJsonString(new() { WriteIndented = true }));
        }
        string S(JsonNode? n) => n?.ToString() ?? "";
        long L(JsonNode? n) => n?.GetValue<long>() ?? 0;
        var nachrichten = alleNachrichten.Where(n => S(n!["art"]) is not ("Frage" or "Antwort")).ToList();
        var schritte = alleSchritte.Where(s => S(s!["block"]).Split(':')[0] is not ("projektion" or "reader")).ToList();

        Assert.Equal(
            ["decide:Trainingslauf/StarteTraining Fertig", "apply:Trainingslauf/TrainingAngefordert Fertig", "decide:Trainingslauf/MeldeTrainingBegonnen Fertig",
             "apply:Trainingslauf/TrainingBegonnen Fertig", "decide:Trainingslauf/MeldeTrainingBegonnen Doppelt", "decide:Trainingslauf/MeldeTrainingGescheitert Fertig",
             "apply:Trainingslauf/TrainingGescheitert Fertig", "decide:Trainingslauf/MeldeTrainingGescheitert Fertig"],
            schritte.Select(s => $"{S(s!["block"])} {S(s["ergebnis"])}"));
        Assert.Equal(["Command StarteTraining", "Event TrainingAngefordert", "Command MeldeTrainingBegonnen", "Event TrainingBegonnen", "Frist MarkiereAlsHaengengeblieben",
                "Command MeldeTrainingGescheitert", "Event TrainingGescheitert", "Command MeldeTrainingGescheitert", "Hinweis TrainingBereitsBeendet"],
            nachrichten.Select(n => $"{S(n!["art"])} {S(n["typ"])}"));

        // Absender: von draußen nennt sie, wer sie schickte; sonst den Schritt. Jede Ursache steht vor ihrer Wirkung.
        Assert.Equal(["akteur:KIOperator", "akteur:TrainingsSystem", "akteur:TrainingsSystem", "akteur:TrainingsSystem"], nachrichten.Where(n => n!["aus_schritt"] is null).Select(n => S(n!["von"])));
        foreach (var s in alleSchritte) foreach (var e in s!["eingang"]!.AsArray()) Assert.True(L(alleNachrichten[(int)L(e) - 1]!["aus_schritt"]) < L(s["nr"]));

        // Der Stand: Decide ändert nichts, Apply schließt an, und jeder Schritt beginnt, wo der vorige endete.
        string Status(JsonNode? stand) => S(stand!["Status"]);
        Assert.All(schritte.Where(s => S(s!["block"]).StartsWith("decide")), s => Assert.True(JsonNode.DeepEquals(s!["vorher"], s["nachher"])));
        Assert.Equal(["Angefordert → Laeuft", "Laeuft → Gescheitert"], schritte.Where(s => S(s!["block"]).StartsWith("apply")).Skip(1).Select(s => $"{Status(s!["vorher"])} → {Status(s["nachher"])}"));
        Assert.Equal("Speicher voll", S(schritte[6]!["nachher"]!["Fehlergrund"]));
        Assert.Equal(["1", "2", "4"], nachrichten.Where(n => S(n!["art"]) == "Event").Select(n => S(n!["version"])));

        // Die Projektion: je Event ein Schritt mit seiner Zeile; die erste gab es noch nicht, jede weitere beginnt, wo die vorige endete.
        var zeile = "TrainingslaufReadModel/" + lauf;
        var projektion = alleSchritte.Where(s => S(s!["block"]).StartsWith("projektion:TrainingslaufProjektion/")).ToList();
        Assert.Equal(["TrainingAngefordert", "TrainingBegonnen", "TrainingGescheitert"], projektion.Select(s => S(s!["block"]).Split('/')[1]));
        Assert.Equal(["TrainingAngefordert", "TrainingBegonnen", "TrainingGescheitert"], projektion.Select(s => S(alleNachrichten[(int)L(s!["eingang"]![0]) - 1]!["typ"])));
        Assert.True(projektion[0]!["vorher"]!.AsObject().ContainsKey(zeile) && projektion[0]!["vorher"]![zeile] is null);
        foreach (var (vor, nach) in projektion.Zip(projektion.Skip(1))) Assert.True(JsonNode.DeepEquals(vor!["nachher"], nach!["vorher"]));
        Assert.Equal("Speicher voll", S(projektion[2]!["nachher"]![zeile]!["Fehlergrund"]));

        // Der Reader: die Frage nennt, wer sie stellte; die Antwort zeigt, was die Projektion schrieb.
        var reader = Assert.Single(alleSchritte, s => S(s!["block"]) == "reader:TrainingslaufReader/HoleTrainingslauf");
        Assert.Equal("akteur:KIOperator", S(alleNachrichten[(int)L(reader!["eingang"]![0]) - 1]!["von"]));
        Assert.Equal("Gescheitert", S(Assert.Single(alleNachrichten, n => L(n!["aus_schritt"]) == L(reader["nr"]))!["felder"]!["Status"]));
    }
}
