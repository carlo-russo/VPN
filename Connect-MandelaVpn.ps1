[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$Disconnect,
    [switch]$KeepOtherVpnConnections,
    [ValidateRange(1, 120)]
    [int]$TimeoutSeconds = 4
)

$ErrorActionPreference = 'Stop'

$profileName = 'Mandela VPN'
$serverAddress = 'vpn.nmmu.ac.za'
$rasdialPath = Join-Path $env:WINDIR 'System32\rasdial.exe'
$phonebookPath = Join-Path $env:APPDATA 'Microsoft\Network\Connections\Pbk\rasphone.pbk'

$nativeCredentialSource = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;

namespace NMUVpnScript
{
    public static class RasCredentialStore
    {
        private const int MaxUserNameLength = 257;
        private const int MaxPasswordLength = 257;
        private const int MaxDomainLength = 16;
        private const int HeaderSize = sizeof(uint) * 2;
        private const int CredentialMask = 0x1 | 0x2;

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

        public static void Save(string phonebook, string entryName, string userName, SecureString password)
        {
            if (String.IsNullOrWhiteSpace(userName) || userName.Length > MaxUserNameLength - 1)
                throw new ArgumentException("Enter a student email address of no more than 256 characters.");
            if (password == null || password.Length == 0 || password.Length > MaxPasswordLength - 1)
                throw new ArgumentException("The password is empty or too long for the Windows VPN profile.");

            int bufferSize = HeaderSize +
                (MaxUserNameLength + MaxPasswordLength + MaxDomainLength) * sizeof(char);
            IntPtr credentials = Marshal.AllocHGlobal(bufferSize);
            IntPtr passwordPointer = IntPtr.Zero;

            try
            {
                Clear(credentials, bufferSize);
                Marshal.WriteInt32(credentials, 0, bufferSize);
                Marshal.WriteInt32(credentials, sizeof(uint), 0x1 | 0x2 | 0x4);
                WriteText(credentials, HeaderSize, userName, MaxUserNameLength - 1);

                passwordPointer = Marshal.SecureStringToGlobalAllocUnicode(password);
                for (int index = 0; index < password.Length; index++)
                {
                    short character = Marshal.ReadInt16(passwordPointer, index * sizeof(char));
                    Marshal.WriteInt16(
                        credentials,
                        HeaderSize + MaxUserNameLength * sizeof(char) + index * sizeof(char),
                        character);
                }

                uint result = RasSetCredentialsW(phonebook, entryName, credentials, false);
                if (result != 0)
                    throw new Win32Exception((int)result, "Windows could not save the VPN sign-in.");
            }
            finally
            {
                if (passwordPointer != IntPtr.Zero)
                    Marshal.ZeroFreeGlobalAllocUnicode(passwordPointer);
                Clear(credentials, bufferSize);
                Marshal.FreeHGlobal(credentials);
            }

            if (!Verify(phonebook, entryName, userName))
                throw new InvalidOperationException(
                    "Windows did not retain the student email and password for this VPN profile.");
        }

        private static bool Verify(string phonebook, string entryName, string userName)
        {
            int bufferSize = HeaderSize +
                (MaxUserNameLength + MaxPasswordLength + MaxDomainLength) * sizeof(char);
            IntPtr credentials = Marshal.AllocHGlobal(bufferSize);

            try
            {
                Clear(credentials, bufferSize);
                Marshal.WriteInt32(credentials, 0, bufferSize);
                Marshal.WriteInt32(credentials, sizeof(uint), CredentialMask);

                uint result = RasGetCredentialsW(phonebook, entryName, credentials);
                if (result != 0)
                    throw new Win32Exception((int)result, "Windows could not verify the saved VPN sign-in.");

                int mask = Marshal.ReadInt32(credentials, sizeof(uint));
                string savedUserName = Marshal.PtrToStringUni(
                    IntPtr.Add(credentials, HeaderSize),
                    MaxUserNameLength).TrimEnd('\0');

                return (mask & CredentialMask) == CredentialMask
                    && String.Equals(savedUserName, userName, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Clear(credentials, bufferSize);
                Marshal.FreeHGlobal(credentials);
            }
        }

        private static void WriteText(IntPtr destination, int offset, string value, int maximumLength)
        {
            if (value.Length > maximumLength)
                throw new ArgumentException("The student email address is too long.");

            for (int index = 0; index < value.Length; index++)
                Marshal.WriteInt16(destination, offset + index * sizeof(char), value[index]);
        }

        private static void Clear(IntPtr destination, int length)
        {
            Marshal.Copy(new byte[length], 0, destination, length);
        }
    }
}
'@

function ConvertTo-WindowsCommandLineArgument {
    param([Parameter(Mandatory)][string]$Value)

    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append('"')
    $backslashCount = 0

    foreach ($character in $Value.ToCharArray()) {
        if ([int]$character -eq 92) {
            $backslashCount++
            continue
        }

        if ([int]$character -eq 34) {
            [void]$builder.Append(('\' * (2 * $backslashCount + 1)))
            [void]$builder.Append('"')
        }
        else {
            if ($backslashCount -gt 0) {
                [void]$builder.Append(('\' * $backslashCount))
            }
            [void]$builder.Append($character)
        }

        $backslashCount = 0
    }

    if ($backslashCount -gt 0) {
        [void]$builder.Append(('\' * (2 * $backslashCount)))
    }
    [void]$builder.Append('"')
    $builder.ToString()
}

function Invoke-RasDial {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][int]$TimeoutMilliseconds
    )

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $rasdialPath
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true

    $argumentListProperty = $startInfo.GetType().GetProperty('ArgumentList')
    if ($null -ne $argumentListProperty) {
        $argumentList = $argumentListProperty.GetValue($startInfo, $null)
        foreach ($argument in $Arguments) {
            [void]$argumentList.Add($argument)
        }
    }
    else {
        $startInfo.Arguments = (($Arguments | ForEach-Object {
            ConvertTo-WindowsCommandLineArgument -Value $_
        }) -join ' ')
    }

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo

    if (-not $process.Start()) {
        throw 'Windows could not start rasdial.exe.'
    }

    $outputTask = $process.StandardOutput.ReadToEndAsync()
    $errorTask = $process.StandardError.ReadToEndAsync()

    try {
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            $process.Kill()
            $process.WaitForExit()
            throw [TimeoutException]::new(
                "The VPN dial did not complete within $TimeoutSeconds seconds.")
        }

        $output = $outputTask.GetAwaiter().GetResult()
        $errorOutput = $errorTask.GetAwaiter().GetResult()
        $details = if ([string]::IsNullOrWhiteSpace($errorOutput)) {
            $output.Trim()
        }
        else {
            $errorOutput.Trim()
        }

        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output   = $details
        }
    }
    finally {
        $process.Dispose()
    }
}

function Get-CurrentVpnConnections {
    @(Get-VpnConnection -ErrorAction Stop)
}

function Get-MandelaVpnStatus {
    $connection = Get-VpnConnection -Name $profileName -ErrorAction SilentlyContinue
    if ($null -eq $connection) {
        return 'Disconnected'
    }

    [string]$connection.ConnectionStatus
}

if (-not ('NMUVpnScript.RasCredentialStore' -as [type])) {
    Add-Type -TypeDefinition $nativeCredentialSource -Language CSharp -ErrorAction Stop
}

if ($Disconnect) {
    if ($PSCmdlet.ShouldProcess($profileName, 'Disconnect')) {
        $result = Invoke-RasDial -Arguments @($profileName, '/disconnect') -TimeoutMilliseconds 1000
        if ($result.ExitCode -ne 0 -and (Get-MandelaVpnStatus) -eq 'Connected') {
            throw "Could not disconnect $profileName. $($result.Output)"
        }
        Write-Host "$profileName disconnected."
    }
    return
}

if (-not (Test-Path -LiteralPath $rasdialPath)) {
    throw "rasdial.exe was not found at $rasdialPath."
}

$existingProfile = Get-VpnConnection -Name $profileName -ErrorAction SilentlyContinue
$profileAction = if ($null -eq $existingProfile) { 'Create' } else { 'Update' }
if (-not $PSCmdlet.ShouldProcess($profileName, "$profileAction VPN profile")) {
    return
}

$profileParameters = @{
    Name                  = $profileName
    ServerAddress         = $serverAddress
    TunnelType            = 'Automatic'
    AuthenticationMethod  = 'MSChapv2'
    EncryptionLevel       = 'Optional'
    SplitTunneling        = $true
    RememberCredential    = $true
    UseWinlogonCredential = $false
    Force                 = $true
}

if ($null -eq $existingProfile) {
    Add-VpnConnection @profileParameters | Out-Null
}
else {
    Set-VpnConnection @profileParameters | Out-Null
}

$credential = Get-Credential -Message 'Enter your NMU student email and VPN password.'
if ($null -eq $credential) {
    throw 'VPN sign-in was cancelled.'
}

if (-not $PSCmdlet.ShouldProcess($profileName, 'Save sign-in in Windows VPN credential storage')) {
    $credential.Password.Dispose()
    return
}

try {
    [NMUVpnScript.RasCredentialStore]::Save(
        $phonebookPath,
        $profileName,
        $credential.UserName,
        $credential.Password)
}
finally {
    $credential.Password.Dispose()
}

if (-not $KeepOtherVpnConnections) {
    $otherConnections = Get-CurrentVpnConnections |
        Where-Object {
            $_.ConnectionStatus -eq 'Connected' -and
            $_.Name -ne $profileName
        }

    foreach ($connection in $otherConnections) {
        if (-not $PSCmdlet.ShouldProcess($connection.Name, 'Disconnect other Windows VPN')) {
            continue
        }

        $result = Invoke-RasDial -Arguments @($connection.Name, '/disconnect') -TimeoutMilliseconds 10000
        if ($result.ExitCode -ne 0) {
            $stillConnected = Get-CurrentVpnConnections |
                Where-Object { $_.Name -eq $connection.Name -and $_.ConnectionStatus -eq 'Connected' }
            if ($stillConnected) {
                throw "Could not disconnect VPN '$($connection.Name)'. $($result.Output)"
            }
        }
    }

    $remainingConnections = Get-CurrentVpnConnections |
        Where-Object {
            $_.ConnectionStatus -eq 'Connected' -and
            $_.Name -ne $profileName
        }
    if ($remainingConnections) {
        $names = ($remainingConnections | ForEach-Object { $_.Name }) -join ', '
        throw "Other Windows VPN connection(s) are still active: $names."
    }
}

if (-not $PSCmdlet.ShouldProcess($profileName, 'Connect')) {
    return
}

$deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)

try {
    $disconnectResult = Invoke-RasDial `
        -Arguments @($profileName, '/disconnect') `
        -TimeoutMilliseconds 1000

    if ($disconnectResult.ExitCode -ne 0 -and (Get-MandelaVpnStatus) -eq 'Connected') {
        throw "Could not clear the existing VPN session. $($disconnectResult.Output)"
    }

    $remainingMilliseconds = [int][Math]::Max(1, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
    $dialResult = Invoke-RasDial `
        -Arguments @($profileName) `
        -TimeoutMilliseconds $remainingMilliseconds

    if ($dialResult.ExitCode -ne 0) {
        $isPortAlreadyOpen = $dialResult.Output -match '(?i)error\s*633|specified port is already open'
        if (-not $isPortAlreadyOpen) {
            throw "VPN connection failed. $($dialResult.Output)"
        }

        $remainingMilliseconds = [int][Math]::Max(1, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $null = Invoke-RasDial `
            -Arguments @($profileName, '/disconnect') `
            -TimeoutMilliseconds ([Math]::Min(1000, $remainingMilliseconds))

        $remainingMilliseconds = [int][Math]::Max(1, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $dialResult = Invoke-RasDial `
            -Arguments @($profileName) `
            -TimeoutMilliseconds $remainingMilliseconds

        if ($dialResult.ExitCode -ne 0) {
            throw "VPN connection failed after port recovery. $($dialResult.Output)"
        }
    }

    while ((Get-MandelaVpnStatus) -ne 'Connected' -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }

    if ((Get-MandelaVpnStatus) -ne 'Connected') {
        throw "Windows did not report $profileName connected within $TimeoutSeconds seconds."
    }

    Write-Host "$profileName connected."
}
catch {
    $connectionError = $_.Exception.Message
    try {
        $cleanupResult = Invoke-RasDial `
            -Arguments @($profileName, '/disconnect') `
            -TimeoutMilliseconds 1000
        if ($cleanupResult.ExitCode -ne 0 -and (Get-MandelaVpnStatus) -eq 'Connected') {
            throw "Windows could not clear the VPN port. $($cleanupResult.Output)"
        }
    }
    catch {
        throw "VPN connection failed: $connectionError Cleanup also failed: $($_.Exception.Message)"
    }

    throw "VPN connection failed: $connectionError"
}
