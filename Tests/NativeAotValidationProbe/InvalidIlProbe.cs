namespace NativeAotValidationProbe;

// Deliberately reproduces dotnet/roslyn#86722. No application calls ToString.
// This assembly is included only by the explicit negative-control option.
internal sealed record InvalidIlProbe
{
    public ProbeView Value => new ProbeView();
}

internal readonly ref struct ProbeView
{
}
