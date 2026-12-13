using System.Buffers;
using System.Runtime.CompilerServices;

namespace LabCsharpAsyncMemory.Api;

public static class PooledBuffers
{
    public static BufferAllocationResult Rent(int size, int iterations)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        int arrayLength = 0;
        for (int index = 0; index < iterations; index++)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                // The rented array can be longer than size. Only the first size bytes belong to this call.
                arrayLength = buffer.Length;
                Fill(buffer, size);
            }
            finally
            {
                // Return in finally, or an exception leaks the array out of the pool.
                // clearArray wipes the bytes so the next renter cannot read them. Use it when the data is sensitive.
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }

            // buffer must not be touched after Return. Another caller may already own it.
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return new BufferAllocationResult("ArrayPool.Shared", size, arrayLength, iterations, allocated);
    }

    public static BufferAllocationResult Allocate(int size, int iterations)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        int arrayLength = 0;
        for (int index = 0; index < iterations; index++)
        {
            byte[] buffer = new byte[size];
            arrayLength = buffer.Length;
            Fill(buffer, size);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return new BufferAllocationResult("new byte[]", size, arrayLength, iterations, allocated);
    }

    // NoInlining keeps the array escaping into a call, so the JIT cannot drop or stack-allocate it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(byte[] buffer, int size)
    {
        buffer.AsSpan(0, size).Fill(0x2A);
    }
}
