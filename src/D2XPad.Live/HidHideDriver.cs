using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using D2XPad.Capture;
using Microsoft.Win32.SafeHandles;

namespace D2XPad.Live;

internal sealed class HidHideDriver(SafeFileHandle handle) : IDisposable
{
    private const uint DeviceType = 32769, FileReadData = 1, MethodBuffered = 0;
    private const uint GenericRead = 0x80000000, OpenExisting = 3, FileAttributeNormal = 0x80;
    private const uint VolumeNameNt = 2;
    private const int MaxListBytes = 1024 * 1024, MaxImagePath = 32768;
    private static readonly Encoding MultiStringEncoding = new UnicodeEncoding(false, false, true);

    private enum Function : uint
    {
        GetWhitelist = 2048, SetWhitelist = 2049, GetBlacklist = 2050, SetBlacklist = 2051,
        GetActive = 2052, SetActive = 2053, GetInverse = 2054
    }

    public static HidHideDriver Open()
    {
        var driver = CreateFileW(@"\\.\HidHide", GenericRead, FileShare.ReadWrite | FileShare.Delete, nint.Zero,
            OpenExisting, FileAttributeNormal, nint.Zero);
        if (!driver.IsInvalid) return new(driver);

        int code = Marshal.GetLastWin32Error();
        driver.Dispose();
        throw new IOException(code switch
        {
            2 or 3 or 55 or 433 => "HidHide is unavailable. Install HidHide and restart Windows.",
            5 or 32 or 170 => "Could not open HidHide. Close HidHide Configuration Client and try again.",
            _ => "Could not open HidHide."
        }, new Win32Exception(code));
    }

    public bool IsActive
    {
        get => ReadFlag(Function.GetActive);
        set
        {
            Request(Function.SetActive, input: [value ? (byte)1 : (byte)0]);
            if (ReadFlag(Function.GetActive) != value)
                throw new IOException("HidHide did not update its device hiding state.");
        }
    }

    public bool IsInverse => ReadFlag(Function.GetInverse);

    public string[] HiddenDevices
    {
        get => ReadList(Function.GetBlacklist);
        set => WriteList(Function.SetBlacklist, value);
    }

    public string[] AllowedApplications
    {
        get => ReadList(Function.GetWhitelist);
        set => WriteList(Function.SetWhitelist, value);
    }

    public static string ResolveDeviceInstanceId(string deviceInterfacePath) =>
        RawInput.PhysicalDeviceInstanceId(deviceInterfacePath) ??
        throw new IOException("Could not identify the selected physical HID device for HidHide.");

    public static string ResolveApplicationImagePath(string absoluteExePath)
    {
        if (!Path.IsPathFullyQualified(absoluteExePath))
            throw new ArgumentException("The application path must be absolute.", nameof(absoluteExePath));

        using var image = File.OpenHandle(absoluteExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var path = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(image, path, (uint)path.Capacity, VolumeNameNt);
        if (length >= path.Capacity && length <= MaxImagePath)
        {
            path = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(image, path, (uint)path.Capacity, VolumeNameNt);
        }
        if (length == 0)
            throw new IOException("Could not resolve the application image for HidHide.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (length >= path.Capacity || !path.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("HidHide requires a fully qualified device path for the application image.");
        return path.ToString();
    }

    private bool ReadFlag(Function function)
    {
        byte[] buffer = new byte[1];
        if (Request(function, output: buffer) != buffer.Length || buffer[0] > 1)
            throw new InvalidDataException("HidHide returned an invalid status value.");
        return buffer[0] != 0;
    }

    private string[] ReadList(Function function)
    {
        // The driver returns the required length when called without an output buffer.
        uint needed = Request(function);
        if (needed < 2 || needed > MaxListBytes || needed % 2 != 0)
            throw new InvalidDataException("HidHide returned an invalid list size.");

        var buffer = new byte[needed];
        uint size = Request(function, output: buffer);
        if (size != needed)
            throw new InvalidDataException("HidHide returned an incomplete list.");
        return DecodeList(buffer);
    }

    internal static string[] DecodeList(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < sizeof(char) || buffer.Length % sizeof(char) != 0)
            throw new InvalidDataException("HidHide returned an invalid list size.");
        var characters = MemoryMarshal.Cast<byte, char>(buffer);
        if (characters[0] == '\0') return [];

        // Older HidHide drivers can report a size larger than the MULTI_SZ they actually wrote.
        int terminator = characters.IndexOf("\0\0".AsSpan());
        if (terminator < 0)
            throw new InvalidDataException("HidHide returned an unterminated list.");
        try { return MultiStringEncoding.GetString(buffer[..(terminator * sizeof(char))]).Split('\0'); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("HidHide returned invalid UTF-16.", ex); }
    }

    private void WriteList(Function function, string[] entries)
    {
        if (entries.Any(entry => string.IsNullOrEmpty(entry) || entry.Contains('\0')))
            throw new ArgumentException("HidHide list items must be nonempty and may not contain a null character.", nameof(entries));

        string value = entries.Length == 0 ? "\0" : string.Join('\0', entries) + "\0\0";
        if (MultiStringEncoding.GetByteCount(value) > MaxListBytes)
            throw new InvalidDataException("The HidHide list is too large.");
        Request(function, input: MultiStringEncoding.GetBytes(value));
    }

    private uint Request(Function function, byte[]? input = null, byte[]? output = null)
    {
        uint code = (DeviceType << 16) | (FileReadData << 14) | ((uint)function << 2) | MethodBuffered;
        if (!DeviceIoControl(handle, code, input, (uint)(input?.Length ?? 0), output,
            (uint)(output?.Length ?? 0), out uint returned, nint.Zero))
            throw new IOException($"HidHide could not complete {function}.", new Win32Exception(Marshal.GetLastWin32Error()));
        return returned;
    }

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        uint disposition, uint attributes, nint template);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] StringBuilder path, uint length, uint flags);

    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, uint inputLength,
        [Out] byte[]? output, uint outputLength, out uint returned, nint overlapped);
}
