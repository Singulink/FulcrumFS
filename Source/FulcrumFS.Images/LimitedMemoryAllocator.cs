using System.Buffers;
using SixLabors.ImageSharp.Memory;

namespace FulcrumFS.Images;

/// <summary>
/// Takes its memory from another allocator and limits the total size of what is allocated at a time, until the limit is removed. An allocation past the limit
/// throws an <see cref="InvalidMemoryOperationException"/>.
/// </summary>
internal sealed class LimitedMemoryAllocator : MemoryAllocator
{
    // The size of the largest buffers that the default allocator divides an image into, which is also the largest row of pixels that it supports.
    private const int MaxBufferSize = 32 * 1024 * 1024; // 32 MB

    private readonly MemoryAllocator _source;

    /// <summary>
    /// Initializes a new instance of the <see cref="LimitedMemoryAllocator"/> class with the allocator to take memory from and the limit in bytes.
    /// </summary>
    public LimitedMemoryAllocator(MemoryAllocator source, long limit)
    {
        _source = source;

        MemoryGroupAllocationLimitBytes = source.MemoryGroupAllocationLimitBytes;
        SingleBufferAllocationLimitBytes = source.SingleBufferAllocationLimitBytes;
        AccumulativeAllocationLimitBytes = limit;
    }

    /// <summary>
    /// Removes the limit on the total size, for an image that outlives the operation that was limited.
    /// </summary>
    public void RemoveLimit() => AccumulativeAllocationLimitBytes = long.MaxValue;

    /// <inheritdoc/>
    protected override int GetBufferCapacityInBytes() => Math.Min(MaxBufferSize, SingleBufferAllocationLimitBytes);

    /// <inheritdoc/>
    protected override AllocationTrackedMemoryManager<T> AllocateCore<T>(int length, AllocationOptions options = AllocationOptions.None)
    {
        return new Buffer<T>(_source.Allocate<T>(length, options));
    }

    private sealed class Buffer<T>(IMemoryOwner<T> owner) : AllocationTrackedMemoryManager<T> where T : struct
    {
        public override Span<T> GetSpan() => owner.Memory.Span;

        // The handle unpins the memory of the owner itself when it is disposed.
        public override MemoryHandle Pin(int elementIndex = 0) => owner.Memory[elementIndex..].Pin();

        public override void Unpin() { }

        protected override void DisposeCore(bool disposing)
        {
            if (disposing)
                owner.Dispose();
        }
    }
}
