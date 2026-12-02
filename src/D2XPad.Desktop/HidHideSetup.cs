using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace D2XPad.Desktop;

internal enum HidHideInstallation { Unknown, Missing, Unavailable, Ready }

internal static class HidHideSetup
{
    private const string InstallerFile = "HidHide_1.5.230_x64.exe";
    private const string InstallerUrl = "https://github.com/nefarius/HidHide/releases/download/v1.5.230.0/" + InstallerFile;
    private const string InstallerSha256 = "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6";
    private const string Publisher = "Nefarius Software Solutions e.U.";
    private const int DownloadLimit = 16 * 1024 * 1024;
    private const int ServiceDoesNotExist = 1060;
    private const uint Connect = 1, QueryStatus = 4, Running = 4;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(3) };

    public static HidHideInstallation Check()
    {
        using var manager = OpenSCManagerW(null, null, Connect);
        if (manager.IsInvalid) return HidHideInstallation.Unknown;
        using var service = OpenServiceW(manager, "HidHide", QueryStatus);
        if (service.IsInvalid)
            return Marshal.GetLastPInvokeError() == ServiceDoesNotExist
                ? HidHideInstallation.Missing : HidHideInstallation.Unknown;
        if (!QueryServiceStatus(service, out var status)) return HidHideInstallation.Unknown;
        return status.CurrentState == Running ? HidHideInstallation.Ready : HidHideInstallation.Unavailable;
    }

    public static async Task<int> InstallAsync(CancellationToken token, IProgress<string>? progress = null)
    {
        string directory = Directory.CreateTempSubdirectory("D2XPad-HidHide-").FullName;
        string path = Path.Combine(directory, InstallerFile);
        try
        {
            await DownloadAsync(path, token).ConfigureAwait(false);
            using var installer = File.OpenRead(path);
            await Task.Run(() => VerifyInstaller(path, installer), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            progress?.Report("Installing HidHide. Approve the Windows prompt if shown.");
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = directory
            };
            using var process = await Task.Run(() => Process.Start(start)
                ?? throw new IOException("Windows did not start HidHide setup."), token).ConfigureAwait(false);
            // Keep the verified file until setup has exited, including while its elevation prompt is open.
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        finally
        {
            try
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadAsync(string path, CancellationToken token)
    {
        using var response = await Client.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > DownloadLimit or 0)
            throw new InvalidDataException("The HidHide download has an unexpected size.");
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        byte[] buffer = new byte[65536];
        long length = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            length += read;
            if (length > DownloadLimit) throw new InvalidDataException("The HidHide download exceeded the size limit.");
            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        if (response.Content.Headers.ContentLength is { } expected && length != expected)
            throw new InvalidDataException("The HidHide download did not complete.");
    }

    internal static void VerifyInstallerMetadata(long length, string sha256, bool signatureTrusted, string? publisher)
    {
        if (length <= 0 || length > DownloadLimit || !string.Equals(sha256, InstallerSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded HidHide installer does not match the verified release.");
        if (!signatureTrusted || !string.Equals(publisher, Publisher, StringComparison.Ordinal))
            throw new InvalidDataException("The downloaded HidHide installer has an untrusted signature or publisher.");
    }

    private static void VerifyInstaller(string path, FileStream installer)
    {
        string digest = Convert.ToHexString(SHA256.HashData(installer));
        if (!string.Equals(digest, InstallerSha256, StringComparison.Ordinal))
            throw new InvalidDataException("The downloaded HidHide installer does not match the verified release.");
        bool trusted = HasTrustedSignature(path, installer.SafeFileHandle);
        // X509CertificateLoader cannot extract an Authenticode certificate from a PE file.
#pragma warning disable SYSLIB0057
        using var signedCertificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
        using var certificate = new X509Certificate2(signedCertificate);
        VerifyInstallerMetadata(installer.Length, digest, trusted, certificate.GetNameInfo(X509NameType.SimpleName, false));
    }

    private static bool HasTrustedSignature(string path, SafeFileHandle handle)
    {
        var file = new TrustFileInfo
        {
            Size = (uint)Marshal.SizeOf<TrustFileInfo>(), Path = path, File = handle.DangerousGetHandle()
        };
        nint pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, FileInfo = pointer,
                ProviderFlags = 0x80
            };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            return WinVerifyTrust(new nint(-1), ref action, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<TrustFileInfo>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public nint File, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustData
    {
        public uint Size;
        public nint PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UrlReference;
        public uint ProviderFlags, UiContext;
        public nint SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);

    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint service);
}
