namespace DiscUtils.Streams;

// Validate a retained view when an adapter skips flush work (read-only or pre-cancelled).
// Implementations must not publish metadata or perform backing I/O.
internal interface IFlushGuard
{
    void ValidateFlush();
}
