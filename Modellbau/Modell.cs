using System.Text.Json.Nodes;

namespace Modellbau;

/// <summary>Das Modell des Bractor-editors: ein JSON, gelesen ohne eigene Klassen — was der Erzeuger nicht braucht, lässt er liegen (und gibt es bei <c>GET /modell</c> unverändert zurück).</summary>
public static class Lesen
{
    public static string S(this JsonNode? n, string feld) => n?[feld] is JsonValue v ? v.ToString() : "";
    /// <summary>Wie <see cref="S"/>, aber null, wenn das Feld fehlt.</summary>
    public static string? T(this JsonNode? n, string feld) => n?[feld] is JsonValue v ? v.ToString() : null;
    public static bool B(this JsonNode? n, string feld) => n?[feld] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public static IEnumerable<JsonNode> L(this JsonNode? n, string feld) => (n?[feld] as JsonArray ?? []).OfType<JsonNode>();
    public static IEnumerable<string> Namen(this JsonNode? n, string feld) => L(n, feld).Select(x => x.ToString());
}
