#if NET6_0_OR_GREATER

using System;
using System.Runtime.InteropServices;
using DiscUtils.Streams;

namespace DiscUtils.Windows;

internal sealed unsafe class AlignedNativeBuffer : SafeBuffer
{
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

        // Keep the signed native-size limit when the allocator rounds up for alignment.
        if (byteLength > nint.MaxValue - (alignment - 1))
        {
            throw new OverflowException();
        }

        Initialize((ulong)byteLength);
        SetHandle((nint)NativeMemory.AlignedAlloc((nuint)byteLength, (nuint)alignment));
    }

    protected override bool ReleaseHandle()
    {
        NativeMemory.AlignedFree((void*)handle);
        return true;
    }
}

#endif
