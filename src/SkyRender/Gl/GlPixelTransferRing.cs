using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;

namespace SkyRender;

/// <summary>
/// A ring of pixel-unpack buffer objects for asynchronous texture uploads. A texture
/// upload that reads its bytes from a PBO lets the driver queue the DMA and return
/// immediately, so the loading thread goes on to read/decode the next asset while the
/// transfer completes — with client-memory pointers every <c>TexImage2D</c> copies
/// synchronously. Slots are recycled through fence syncs: a PBO is only refilled once
/// the GPU has consumed its previous contents (or after a bounded wait when every slot
/// is still in flight).
///
/// <para>Context-local (GL thread only). Created lazily by <see cref="GlTextureManager"/>;
/// set <see cref="DisableEnvironmentVariable"/> to 1 to force the direct client-memory
/// path (A/B measurement). A <c>GL_OUT_OF_MEMORY</c> while allocating a PBO deactivates
/// the ring for the rest of the context's life — uploads fall back to the direct path,
/// whose per-upload OOM handling stays in charge.</para>
///
/// <para>Usage: <see cref="TryStage"/> binds a PBO and copies the bytes into it (the PBO
/// stays bound to <c>PIXEL_UNPACK_BUFFER</c>), the caller issues its texture calls with
/// the returned offset as the pointer, then <see cref="Finish"/> records the fence and
/// unbinds — call it in a finally, because a bound unpack PBO turns every later
/// client-pointer upload on the context into an offset read.</para>
/// </summary>
internal sealed class GlPixelTransferRing : IDisposable
{
    /// <summary>Set to "1" to disable PBO staging (direct client-memory uploads).</summary>
    public const string DisableEnvironmentVariable = "SKYRENDER_NO_PBO";

    private const int RingSize = 4;
    /// <summary>Smaller uploads go direct: a PBO round trip costs more than the copy.</summary>
    private const int MinStageBytes = 64 * 1024;
    private const long InitialCapacity = 1 << 20;

    private sealed class Slot
    {
        public int Pbo;
        public long Capacity;
        public IntPtr Fence;
    }

    private readonly List<Slot> _slots = new(RingSize);
    private int _next;
    private Slot? _staged;
    private bool _disposed;

    public bool Active { get; private set; }

    public GlPixelTransferRing()
    {
        Active = (Environment.GetEnvironmentVariable(DisableEnvironmentVariable) ?? "") != "1";
    }

    /// <summary>Binds a PBO large enough for <paramref name="data"/> and copies the bytes
    /// into it. False (and no binding change) when the ring is off, the payload is too
    /// small to be worth it, or the ring deactivated after an allocation failure.</summary>
    public bool TryStage(byte[] data, out int pbo)
    {
        pbo = 0;
        if (!Active || _disposed || data.Length < MinStageBytes) return false;
        var slot = Acquire(data.Length);
        if (slot is null) { Active = false; return false; }
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, slot.Pbo);
        GL.BufferSubData(BufferTarget.PixelUnpackBuffer, IntPtr.Zero, data.Length, data);
        _staged = slot;
        pbo = slot.Pbo;
        return true;
    }

    /// <summary>Records the fence for the last staged slot and unbinds the unpack PBO.
    /// Safe to call twice; call it in a finally so a failed texture upload cannot leave
    /// the unpack PBO bound.</summary>
    public void Finish()
    {
        if (_staged is { } slot)
        {
            _staged = null;
            slot.Fence = GL.FenceSync(SyncCondition.SyncGpuCommandsComplete, WaitSyncFlags.None);
        }
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
    }

    /// <summary>A free slot with room for <paramref name="bytes"/>, or null when a PBO
    /// allocation failed. Reuses a slot whose fence has signalled; waits (bounded) only
    /// when every slot is still in flight.</summary>
    private Slot? Acquire(long bytes)
    {
        // Prefer an already-signalled slot, oldest first.
        for (int probe = 0; probe < _slots.Count; probe++)
        {
            var slot = _slots[(_next + probe) % _slots.Count];
            if (slot.Fence != IntPtr.Zero && !FenceSignalled(slot)) continue;
            _next = (_next + probe + 1) % Math.Max(_slots.Count, 1);
            return EnsureCapacity(slot, bytes);
        }

        // Every slot is in flight: grow to the ring cap before blocking, then wait on
        // the oldest fence — the wait is bounded by one transfer, and the ring exists
        // to overlap transfers with CPU work, not to queue an unbounded amount of them.
        if (_slots.Count < RingSize)
        {
            var extra = new Slot { Capacity = Math.Max(bytes, InitialCapacity) };
            if (!CreatePbo(extra)) return null;
            _slots.Add(extra);
            return extra;
        }
        if (_slots.Count > 0)
        {
            var oldest = _slots[_next % _slots.Count];
            if (oldest.Fence != IntPtr.Zero)
                GL.ClientWaitSync(oldest.Fence, ClientWaitSyncFlags.None, 1_000_000_000);
            GL.DeleteSync(oldest.Fence);
            oldest.Fence = IntPtr.Zero;
            _next = (_next + 1) % _slots.Count;
            return EnsureCapacity(oldest, bytes);
        }

        // Cold ring: allocate the first slot.
        var fresh = new Slot { Capacity = Math.Max(bytes, InitialCapacity) };
        if (!CreatePbo(fresh)) return null;
        _slots.Add(fresh);
        return fresh;
    }

    private static bool FenceSignalled(Slot slot)
    {
        var status = GL.ClientWaitSync(slot.Fence, ClientWaitSyncFlags.None, 0);
        if (status == WaitSyncStatus.AlreadySignaled)
        {
            GL.DeleteSync(slot.Fence);
            slot.Fence = IntPtr.Zero;
            return true;
        }
        return false;
    }

    private Slot? EnsureCapacity(Slot slot, long bytes)
    {
        if (bytes <= slot.Capacity) return slot;
        GL.DeleteBuffer(slot.Pbo);
        slot.Capacity = Math.Max(bytes, slot.Capacity * 2);
        return CreatePbo(slot) ? slot : null;
    }

    private bool CreatePbo(Slot slot)
    {
        slot.Pbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, slot.Pbo);
        GL.BufferData(BufferTarget.PixelUnpackBuffer, new IntPtr(slot.Capacity), IntPtr.Zero,
            BufferUsageHint.StreamDraw);
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
        var err = GL.GetError();
        if (err != ErrorCode.NoError)
        {
            // Allocation refused (low memory): give up on staging for this context;
            // the direct path's own OOM handling stays authoritative.
            GL.DeleteBuffer(slot.Pbo);
            slot.Pbo = 0;
            return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Active = false;
        foreach (var slot in _slots)
        {
            if (slot.Fence != IntPtr.Zero) GL.DeleteSync(slot.Fence);
            if (slot.Pbo != 0) GL.DeleteBuffer(slot.Pbo);
        }
        _slots.Clear();
    }
}
