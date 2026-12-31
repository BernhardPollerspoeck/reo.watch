using Avalonia.Media;
using Avalonia.Media.Immutable;
using ReoWatch.Nvr;

namespace ReoWatch.Controls;

public static class DetectionStyle
{
    /// <summary>Reihenfolge = Wichtigkeit: der erste passende Typ bestimmt Farbe und Titel.</summary>
    public static readonly (DetectionType Type, string Name, IImmutableSolidColorBrush Brush)[] All =
    [
        (DetectionType.Person, "Person", new ImmutableSolidColorBrush(Color.Parse("#FF9F43"))),
        (DetectionType.Vehicle, "Fahrzeug", new ImmutableSolidColorBrush(Color.Parse("#4DA3FF"))),
        (DetectionType.Animal, "Tier", new ImmutableSolidColorBrush(Color.Parse("#3DDC97"))),
        (DetectionType.Other, "Sonstige", new ImmutableSolidColorBrush(Color.Parse("#D68CFF"))),
        (DetectionType.Motion, "Bewegung", new ImmutableSolidColorBrush(Color.Parse("#8B96A5"))),
    ];
}
