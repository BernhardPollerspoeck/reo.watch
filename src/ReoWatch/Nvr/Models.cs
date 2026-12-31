namespace ReoWatch.Nvr;

[Flags]
public enum DetectionType { None = 0, Motion = 1, Person = 2, Vehicle = 4, Animal = 8, Other = 16 }

/// <summary>Alle Zeiten sind Wanduhrzeiten des NVR (Kind = Unspecified).</summary>
public sealed record Recording(DateTime Start, DateTime End, string Size = "");

public sealed record Detection(DateTime Start, DateTime End, DetectionType Types);

public sealed record CameraInfo(int Channel, string Name, string Uid, bool Online, bool DualLens = false);

/// <summary>Zwei-Linsen-Kameras belegen am NVR einen Kanal und zeichnen je Linse einen eigenen Strom auf.</summary>
public enum Lens { Wide, Tele }

public enum NvrErrorKind { Unreachable, PortClosed, LoginFailed, UntrustedCertificate, Protocol }

public sealed class NvrException(NvrErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public NvrErrorKind Kind { get; } = kind;
    /// <summary>SHA-256 des unbekannten Zertifikats, nur bei UntrustedCertificate.</summary>
    public string? Fingerprint { get; init; }
}
