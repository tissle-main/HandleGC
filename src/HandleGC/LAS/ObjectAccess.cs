using System.Runtime.CompilerServices;

namespace HandleGC.LAS;

/// <summary>
/// Access to one object, started by <see cref="ObjectAccessor.Begin"/>. Holds the address of the data part
/// </summary>
/// <remarks>
/// A ref struct: it lives on the stack of the thread that started it and cannot be stored in the heap,
/// so the address cannot outlive the access. Ending it is <see cref="End"/> or <c>using</c>
/// </remarks>
internal readonly unsafe ref struct ObjectAccess
{
    #region Instance
    /// <summary>
    /// Address of the data part of the object. Valid until <see cref="End"/>
    /// </summary>
    internal readonly byte* Data;

    /// <summary>
    /// Handle whose usage count this access holds (slow path), or null (fast path)
    /// </summary>
    private readonly ulong* countedHandle;

    internal ObjectAccess(byte* data, ulong* countedHandle)
    {
        Data = data;
        this.countedHandle = countedHandle;
    }

    /// <summary>
    /// Ends the access. On the fast path this is a single check
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void End()
    {
        ObjectAccessor.CountEnded();
        if(countedHandle is not null)
        {
            ObjectAccessor.EndSlow(countedHandle);
        }
    }

    /// <summary>
    /// Same as <see cref="End"/>, for <c>using</c>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        End();
    }
    #endregion
}
