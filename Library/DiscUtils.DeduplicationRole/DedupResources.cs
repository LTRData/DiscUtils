using System.Runtime.ExceptionServices;

namespace DiscUtils.DeduplicationRole;

internal static class DedupResources
{
    // Every independent owner gets a close attempt. Preserve the opening/reading exception if cleanup also fails.
    internal static void DisposeAll(IEnumerable<IDisposable?> resources, Exception? primary = null)
    {
        List<Exception>? errors = null;
        foreach (var resource in resources)
        {
            try
            {
                resource?.Dispose();
            }
            catch (Exception error)
            {
                errors ??= primary is null ? [] : [primary];
                errors.Add(error);
            }
        }

        if (errors?.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is not null)
            throw new AggregateException(errors);
    }
}
