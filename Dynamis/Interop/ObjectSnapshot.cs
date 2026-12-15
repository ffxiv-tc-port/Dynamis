using Dynamis.Interop.Win32;

namespace Dynamis.Interop;

public class ObjectSnapshot(byte[] data)
{
    public nint?   Address { get; set; }
    public string? Name    { get; set; }

    public bool Live { get; set; } = true;

    public byte[] Data         { get; set; } = data;
    public nuint  Displacement { get; set; } = 0;

    /// <summary> Trailing bytes of <see cref="Data"/> that could not be read and were left zero. </summary>
    public uint UnreadableBytes { get; set; }

    public ClassInfo? Class           { get; set; }
    public byte[]?    HighlightColors { get; set; }

    public ObjectSnapshot? AssociatedSnapshot { get; set; }
    public StackFrame[]?   StackTrace         { get; set; }
}
