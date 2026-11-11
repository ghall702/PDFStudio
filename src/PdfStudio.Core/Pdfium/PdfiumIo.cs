using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PdfStudio.Core.Pdfium;

/// <summary>
/// Random-access byte source handed to PDFium through FPDF_FILEACCESS. PDFium pulls blocks on demand, so an 800 MB
/// document is never read into memory; only the objects needed for the visible pages are parsed.
/// </summary>
public abstract unsafe class PdfByteSource : IDisposable
{
    private GCHandle _self;
    private FpdfFileAccess* _access;

    public abstract long Length { get; }
    protected abstract int Read(long position, Span<byte> destination);

    /// <summary>Unmanaged FPDF_FILEACCESS pointer; valid until Dispose.</summary>
    public FpdfFileAccess* Access
    {
        get
        {
            if (_access == null)
            {
                _self = GCHandle.Alloc(this);
                _access = (FpdfFileAccess*)NativeMemory.AllocZeroed((nuint)sizeof(FpdfFileAccess));
                _access->FileLen = new CULong((nuint)Length);
                _access->GetBlock = &GetBlock;
                _access->Param = GCHandle.ToIntPtr(_self);
            }
            return _access;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetBlock(IntPtr param, CULong position, byte* buffer, CULong size)
    {
        try
        {
            var src = (PdfByteSource)GCHandle.FromIntPtr(param).Target!;
            long pos = (long)position.Value;
            int len = checked((int)size.Value);
            var span = new Span<byte>(buffer, len);
            int total = 0;
            while (total < len)
            {
                int n = src.Read(pos + total, span[total..]);
                if (n <= 0) return 0;
                total += n;
            }
            return 1;
        }
        catch { return 0; }
    }

    public virtual void Dispose()
    {
        if (_access != null) { NativeMemory.Free(_access); _access = null; }
        if (_self.IsAllocated) _self.Free();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Reads from a file with positional reads (no shared seek pointer, safe for on-demand access).</summary>
public sealed class FileByteSource : PdfByteSource
{
    private readonly SafeFileHandle _handle;
    public string Path { get; }
    public override long Length { get; }

    public FileByteSource(string path)
    {
        Path = path;
        // FileShare.ReadWrite|Delete: allow other apps (and our own atomic save) to replace the file while open.
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
    }

    protected override int Read(long position, Span<byte> destination) => RandomAccess.Read(_handle, destination, position);

    public override void Dispose() { base.Dispose(); _handle.Dispose(); }
}

public sealed class MemoryByteSource : PdfByteSource
{
    private readonly ReadOnlyMemory<byte> _data;
    public MemoryByteSource(ReadOnlyMemory<byte> data) => _data = data;
    public override long Length => _data.Length;
    protected override int Read(long position, Span<byte> destination)
    {
        if (position >= _data.Length) return 0;
        int n = (int)Math.Min(destination.Length, _data.Length - position);
        _data.Span.Slice((int)position, n).CopyTo(destination);
        return n;
    }
}

/// <summary>FPDF_FILEWRITE sink writing into a Stream.</summary>
public sealed unsafe class PdfWriteSink : IDisposable
{
    private readonly Stream _stream;
    private GCHandle _self;
    private FpdfFileWriteEx* _writer;
    public Exception? Error { get; private set; }
    public long BytesWritten { get; private set; }

    public PdfWriteSink(Stream stream) => _stream = stream;

    public FpdfFileWriteEx* Writer
    {
        get
        {
            if (_writer == null)
            {
                _self = GCHandle.Alloc(this);
                _writer = (FpdfFileWriteEx*)NativeMemory.AllocZeroed((nuint)sizeof(FpdfFileWriteEx));
                _writer->Version = 1;
                _writer->WriteBlock = &WriteBlock;
                _writer->Handle = GCHandle.ToIntPtr(_self);
            }
            return _writer;
        }
    }

    [UnmanagedCallersOnly]
    private static int WriteBlock(FpdfFileWriteEx* self, void* data, CULong size)
    {
        var sink = (PdfWriteSink)GCHandle.FromIntPtr(self->Handle).Target!;
        try
        {
            sink._stream.Write(new ReadOnlySpan<byte>(data, checked((int)size.Value)));
            sink.BytesWritten += (long)size.Value;
            return 1;
        }
        catch (Exception ex) { sink.Error = ex; return 0; }
    }

    public void Dispose()
    {
        if (_writer != null) { NativeMemory.Free(_writer); _writer = null; }
        if (_self.IsAllocated) _self.Free();
    }
}

/// <summary>Pause handle for progressive rendering: lets a cancelled render stop between PDFium work slices.</summary>
public sealed unsafe class RenderPause : IDisposable
{
    private GCHandle _self;
    private FsdkPause* _pause;
    private readonly CancellationToken _ct;
    public RenderPause(CancellationToken ct) => _ct = ct;

    public FsdkPause* Pointer
    {
        get
        {
            if (_pause == null)
            {
                _self = GCHandle.Alloc(this);
                _pause = (FsdkPause*)NativeMemory.AllocZeroed((nuint)sizeof(FsdkPause));
                _pause->Version = 1;
                _pause->NeedToPauseNow = &NeedToPause;
                _pause->User = GCHandle.ToIntPtr(_self);
            }
            return _pause;
        }
    }

    [UnmanagedCallersOnly]
    private static int NeedToPause(FsdkPause* p)
    {
        var self = (RenderPause)GCHandle.FromIntPtr(p->User).Target!;
        return self._ct.IsCancellationRequested ? 1 : 0;
    }

    public void Dispose()
    {
        if (_pause != null) { NativeMemory.Free(_pause); _pause = null; }
        if (_self.IsAllocated) _self.Free();
    }
}

internal static unsafe class PdfStrings
{
    /// <summary>Null-terminated UTF-8 bytes for FPDF_BYTESTRING arguments.</summary>
    public static byte[] Utf8Z(string? s) => s is null ? new byte[] { 0 } : Encoding.UTF8.GetBytes(s + "\0");

    /// <summary>Reads a UTF-16LE string from a "call twice" API that returns the byte length including the terminator.</summary>
    public static string ReadUtf16(Func<IntPtr, ulong, ulong> call)
    {
        ulong len = call(IntPtr.Zero, 0);
        if (len <= 2) return "";
        var buf = new byte[len];
        fixed (byte* p = buf) call((IntPtr)p, len);
        int chars = (int)(len / 2) - 1;
        return Encoding.Unicode.GetString(buf, 0, chars * 2).TrimEnd('\0');
    }

    public static string ReadAscii(Func<IntPtr, ulong, ulong> call)
    {
        ulong len = call(IntPtr.Zero, 0);
        if (len <= 1) return "";
        var buf = new byte[len];
        fixed (byte* p = buf) call((IntPtr)p, len);
        return Encoding.UTF8.GetString(buf, 0, (int)len - 1).TrimEnd('\0');
    }
}
