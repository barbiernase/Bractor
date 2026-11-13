using Abstractions;
using Bildvorschau.Katalog;

namespace Domain.Uebersetzungen.Bildvorschau;

#pragma warning disable CS9113

/// <summary>Jede fertige Datei, die ein Dateiwächter findet, geht zum Lesen in die Bildaufbereitung (das Kamerasystem darf <see cref="LiesBild"/>).</summary>
public sealed class DateiGefunden_LiesBild_1(DateiGefunden source) : ITranslate<DateiGefunden, LiesBild>
{
    public LiesBild Translate() => new(
        Name: source.Name,
        Pfad: source.Pfad,
        Groesse: source.Groesse,
        ErkanntAm: source.ErkanntAm);
}
