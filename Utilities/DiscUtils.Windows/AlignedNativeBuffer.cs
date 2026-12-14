#if !NET6_0_OR_GREATER

using System;
using System.Runtime.InteropServices;
using DiscUtils.Streams;

namespace DiscUtils.Windows;

internal sealed class AlignedNativeBuffer : SafeBuffer
{
    private readonly nint _allocation;

    internal AlignedNativeBuffer(long byteLength, int alignment) : base(ownsHandle: true)
    {
        if (byteLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        if (!MathUtilities.IsPowerOfTwo(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "Alignment must be a positive power of two.");
        }

        var mask = (nuint)(alignment - 1);
        var allocationSize = checked((nint)(byteLength + (alignment - 1)));
        Initialize((ulong)byteLength);

        _allocation = Marshal.AllocHGlobal(allocationSize);
        try
        {
            // Treat the address as unsigned, including addresses above 2 GiB in a 32-bit process.
            var address = unchecked((nuint)_allocation);
            var padding = ((nuint)alignment - (address & mask)) & mask;
            var alignedAddress = checked(address + padding);
            SetHandle(unchecked((nint)alignedAddress));
        }
        catch
        {
            Marshal.FreeHGlobal(_allocation);
            throw;
        }
    }

    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(_allocation);
        return true;
    }
}

#endif
