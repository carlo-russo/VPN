using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace NMUVpn.Services;

public sealed class VpnConnectionService
{
    public const string ProfileName = "Mandela VPN";
    public const string ServerAddress = "vpn.nmmu.ac.za";
    private const string DialSemaphoreName = @"Local\NMUVpn_RasDial";
    private static readonly TimeSpan ConnectionAttemptTimeout = TimeSpan.FromSeconds(4);

    private const string ConfigureProfileScript = """
        $ErrorActionPreference = 'Stop'
        $existingConnection = Get-VpnConnection -Name 'Mandela VPN' -ErrorAction SilentlyContinue
        if ($null -eq $existingConnection) {
            Add-VpnConnection -Name 'Mandela VPN' -ServerAddress 'vpn.nmmu.ac.za' -TunnelType Automatic -AuthenticationMethod MSChapv2 -EncryptionLevel Optional -SplitTunneling $true -RememberCredential $true -UseWinlogonCredential $false -Force | Out-Null
        }
        else {
            Set-VpnConnection -Name 'Mandela VPN' -ServerAddress 'vpn.nmmu.ac.za' -TunnelType Automatic -AuthenticationMethod MSChapv2 -EncryptionLevel Optional -SplitTunneling $true -RememberCredential $true -UseWinlogonCredential $false -Force | Out-Null
        }
        """;

    private const string ConnectionStatusScript =
        "(Get-VpnConnection -Name 'Mandela VPN' -ErrorAction Stop).ConnectionStatus";

    private const string OtherConnectedVpnNamesScript = """
        $ErrorActionPreference = 'Stop'
        $connectedNames = @(Get-VpnConnection -ErrorAction Stop |
            Where-Object { $_.ConnectionStatus -eq 'Connected' -and $_.Name -ne 'Mandela VPN' } |
            ForEach-Object { $_.Name })
        $connectedNames -join [Environment]::NewLine
        """;

    public async Task EnsureProfileConfiguredAsync()
    {
        await RunPowerShellAsync(ConfigureProfileScript);
    }

    public unsafe void SaveCredentials(string email, SecureString password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentNullException.ThrowIfNull(password);

        if (email.Length > 256)
        {
            throw new VpnOperationException("The student email address is too long for the Windows VPN profile.");
        }

        if (password.Length > 256)
        {
            throw new VpnOperationException("The password is too long for the Windows VPN profile.");
        }

        const int maxUserNameLength = 257;
        const int maxPasswordLength = 257;
        const int maxDomainLength = 16;
        const int headerSize = sizeof(uint) * 2;
        var bufferSize = headerSize + (maxUserNameLength + maxPasswordLength + maxDomainLength) * sizeof(char);
        var credentials = Marshal.AllocHGlobal(bufferSize);
        var passwordPointer = IntPtr.Zero;

        try
        {
            new Span<byte>((void*)credentials, bufferSize).Clear();
            Marshal.WriteInt32(credentials, 0, bufferSize);
            Marshal.WriteInt32(credentials, sizeof(uint), 0x1 | 0x2 | 0x4);
            WriteText(credentials, headerSize, email, maxUserNameLength - 1);

            passwordPointer = Marshal.SecureStringToGlobalAllocUnicode(password);
            for (var index = 0; index < password.Length; index++)
            {
                var character = Marshal.ReadInt16(passwordPointer, index * sizeof(char));
                Marshal.WriteInt16(credentials, headerSize + maxUserNameLength * sizeof(char) + index * sizeof(char), character);
            }

            var phonebookPath = GetUserPhonebookPath();
            var result = RasSetCredentialsW(phonebookPath, ProfileName, credentials, false);
            if (result != 0)
            {
                throw new VpnOperationException(
                    $"Windows could not securely save the VPN sign-in (error {result}).");
            }

            VerifySavedCredentials(phonebookPath, email);
        }
        finally
        {
            if (passwordPointer != IntPtr.Zero)
            {
                Marshal.ZeroFreeGlobalAllocUnicode(passwordPointer);
            }

            new Span<byte>((void*)credentials, bufferSize).Clear();
            Marshal.FreeHGlobal(credentials);
        }
    }

    public async Task<IReadOnlyList<string>> ConnectAsync(string email, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ConnectionAttemptTimeout);
        var operationToken = timeoutSource.Token;
        operationToken.ThrowIfCancellationRequested();

        using var dialSemaphore = new Semaphore(1, 1, DialSemaphoreName);
        if (!dialSemaphore.WaitOne(0))
        {
            throw new VpnOperationException(
                "Another NMU VPN connection attempt is already in progress. Wait for it to finish, then retry.");
        }

        var dialStarted = false;
        var dialSucceeded = false;
        try
        {
            var disconnectedNames = new HashSet<string>(
                await DisconnectOtherVpnConnectionsAsync(operationToken),
                StringComparer.OrdinalIgnoreCase);
            if (await IsConnectedAsync(operationToken))
            {
                var existingConnectionCleanup = await DisconnectOtherVpnConnectionsAsync(operationToken);
                disconnectedNames.UnionWith(existingConnectionCleanup);
                return disconnectedNames.ToArray();
            }

            VerifySavedCredentials(GetUserPhonebookPath(), email);
            await RunRasDialAsync(operationToken, ProfileName, "/disconnect");
            dialStarted = true;
            try
            {
                await RunRasDialAsync(operationToken, ProfileName);
            }
            catch (VpnOperationException exception) when (IsPortAlreadyOpenError(exception.Message))
            {
                await RunRasDialAsync(operationToken, ProfileName, "/disconnect");
                await RunRasDialAsync(operationToken, ProfileName);
            }

            dialSucceeded = true;

            var disconnectedAfterConnect = await DisconnectOtherVpnConnectionsAsync(operationToken);
            disconnectedNames.UnionWith(disconnectedAfterConnect);

            if (!await IsConnectedAsync(operationToken))
            {
                throw new VpnOperationException(
                    "Windows finished dialing, but the Mandela VPN profile is not connected.");
            }

            return disconnectedNames.ToArray();
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            if (dialStarted)
            {
                await StopDialAsync();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new VpnOperationException(
                $"Windows VPN connection did not complete within {ConnectionAttemptTimeout.TotalSeconds:0} seconds.");
        }
        catch (VpnOperationException exception) when (dialStarted && !dialSucceeded)
        {
            try
            {
                await StopDialAsync();
            }
            catch (VpnOperationException disconnectException)
            {
                throw new VpnOperationException(
                    $"{exception.Message} Windows could not clear the VPN port: {disconnectException.Message}");
            }

            throw;
        }
        catch (VpnOperationException exception) when (dialSucceeded)
        {
            try
            {
                await StopDialAsync();
            }
            catch (VpnOperationException disconnectException)
            {
                throw new VpnOperationException(
                    $"{exception.Message} NMU VPN could not be disconnected during rollback: {disconnectException.Message}");
            }

            throw;
        }
        finally
        {
            dialSemaphore.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        using var dialSemaphore = new Semaphore(1, 1, DialSemaphoreName);
        if (!dialSemaphore.WaitOne(0))
        {
            throw new VpnOperationException(
                "Another NMU VPN operation is already in progress. Wait for it to finish, then retry.");
        }

        try
        {
            await RunRasDialAsync(CancellationToken.None, ProfileName, "/disconnect");
        }
        finally
        {
            dialSemaphore.Release();
        }
    }

    public async Task<bool> IsConnectedAsync(CancellationToken cancellationToken = default)
    {
        var status = await RunPowerShellAsync(ConnectionStatusScript, "VPN status check", cancellationToken);
        return string.Equals(status.Trim(), "Connected", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<string>> GetConnectedOtherVpnNamesAsync(CancellationToken cancellationToken = default)
    {
        var output = await RunPowerShellAsync(OtherConnectedVpnNamesScript, "Other VPN check", cancellationToken);
        return output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => !string.Equals(name, ProfileName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public async Task<IReadOnlyList<string>> DisconnectOtherVpnConnectionsAsync(
        CancellationToken cancellationToken = default)
    {
        var disconnectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attemptedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingNames = await GetConnectedOtherVpnNamesAsync(cancellationToken);
            if (remainingNames.Count == 0)
            {
                return disconnectedNames.ToArray();
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new VpnOperationException(
                    $"Windows could not disconnect other VPN connection(s): {string.Join(", ", remainingNames)}.");
            }

            foreach (var name in remainingNames)
            {
                if (!attemptedNames.Add(name))
                {
                    continue;
                }

                try
                {
                    await RunRasDialAsync(cancellationToken, name, "/disconnect");
                    disconnectedNames.Add(name);
                }
                catch (VpnOperationException exception)
                {
                    var stillConnectedNames = await GetConnectedOtherVpnNamesAsync(cancellationToken);
                    if (stillConnectedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        throw new VpnOperationException(
                            $"Windows could not disconnect VPN connection '{name}'. {exception.Message}");
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    private static void WriteText(IntPtr destination, int offset, string value, int maximumLength)
    {
        if (value.Length > maximumLength)
        {
            throw new VpnOperationException("The student email address is too long for the Windows VPN profile.");
        }

        for (var index = 0; index < value.Length; index++)
        {
            Marshal.WriteInt16(destination, offset + index * sizeof(char), value[index]);
        }
    }

    private static async Task<string> RunPowerShellAsync(
        string script,
        string operation = "Windows VPN setup",
        CancellationToken cancellationToken = default)
    {
        var startInfo = CreateProcessStartInfo("powershell.exe");
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);
        return await RunProcessAsync(startInfo, operation, cancellationToken);
    }

    private static async Task RunRasDialAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var startInfo = CreateProcessStartInfo("rasdial.exe");
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        await RunProcessAsync(startInfo, "Windows VPN connection", cancellationToken);
    }

    private static async Task StopDialAsync()
    {
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await RunRasDialAsync(timeoutSource.Token, ProfileName, "/disconnect");
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new VpnOperationException("Windows did not stop the VPN attempt within 1 second.");
        }
    }

    private static string GetUserPhonebookPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft",
            "Network",
            "Connections",
            "Pbk",
            "rasphone.pbk");
    }

    private static unsafe void VerifySavedCredentials(string phonebookPath, string email)
    {
        const int maxUserNameLength = 257;
        const int maxPasswordLength = 257;
        const int maxDomainLength = 16;
        const int headerSize = sizeof(uint) * 2;
        const int credentialMask = 0x1 | 0x2;
        var bufferSize = headerSize + (maxUserNameLength + maxPasswordLength + maxDomainLength) * sizeof(char);
        var credentials = Marshal.AllocHGlobal(bufferSize);

        try
        {
            new Span<byte>((void*)credentials, bufferSize).Clear();
            Marshal.WriteInt32(credentials, 0, bufferSize);
            Marshal.WriteInt32(credentials, sizeof(uint), credentialMask);
            var result = RasGetCredentialsW(phonebookPath, ProfileName, credentials);
            if (result != 0)
            {
                throw new VpnOperationException(
                    $"Windows could not verify the saved VPN sign-in (error {result}).");
            }

            var mask = Marshal.ReadInt32(credentials, sizeof(uint));
            var savedEmail = Marshal.PtrToStringUni(IntPtr.Add(credentials, headerSize), maxUserNameLength)
                ?.TrimEnd('\0');
            if ((mask & credentialMask) != credentialMask
                || !string.Equals(savedEmail, email, StringComparison.OrdinalIgnoreCase))
            {
                throw new VpnOperationException(
                    "Windows did not retain the student email and password for this VPN profile. Use Change student sign-in and save them again.");
            }
        }
        finally
        {
            new Span<byte>((void*)credentials, bufferSize).Clear();
            Marshal.FreeHGlobal(credentials);
        }
    }

    private static bool IsPortAlreadyOpenError(string message)
    {
        return message.Contains("error 633", StringComparison.OrdinalIgnoreCase)
            || message.Contains("specified port is already open", StringComparison.OrdinalIgnoreCase);
    }

    private static ProcessStartInfo CreateProcessStartInfo(string fileName)
    {
        return new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
    }

    private static async Task<string> RunProcessAsync(
        ProcessStartInfo startInfo,
        string operation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new VpnOperationException($"{operation} could not be started.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new VpnOperationException($"{operation} could not be started: {exception.Message}");
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
                catch (Win32Exception exception)
                {
                    throw new VpnOperationException(
                        $"Windows could not stop the connection attempt: {exception.Message}");
                }
            }

            await process.WaitForExitAsync();
            await standardOutput;
            await standardError;
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;

        if (process.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(error) ? output : error;
            details = string.IsNullOrWhiteSpace(details) ? "No additional details were provided." : details.Trim();
            throw new VpnOperationException($"{operation} failed. {details}");
        }

        return output;
    }

    [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasSetCredentialsW")]
    private static extern uint RasSetCredentialsW(
        string phonebook,
        string entryName,
        IntPtr credentials,
        [MarshalAs(UnmanagedType.Bool)] bool clearCredentials);

    [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasGetCredentialsW")]
    private static extern uint RasGetCredentialsW(
        string phonebook,
        string entryName,
        IntPtr credentials);
}
