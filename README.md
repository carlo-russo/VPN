# NMU VPN

A Windows WPF desktop app for setting up and connecting to the Mandela University VPN with a student email address and password.

## What it does

- Creates or updates the current Windows user's `Mandela VPN` profile for `vpn.nmmu.ac.za`.
- Uses the setup guide's automatic VPN type, MS-CHAPv2 authentication, optional encryption, and split tunneling.
- Saves the password through Windows' VPN credential storage. The app does not write passwords to its settings file or pass them on a command line.
- Starts at Windows sign-in by default and attempts to connect automatically.
- Keeps only one NMU VPN app process running; starting a new instance ends older instances, including hidden tray instances.
- Keeps running in the system tray when its window is closed, monitors the connection, and retries after a disconnect. If all retries fail, it shows an error in the app and a Windows notification.
- Disconnects other active Windows VPN profiles available to the current user before connecting, so NMU VPN is the only active Windows VPN connection. Other VPN clients that do not use Windows VPN profiles are outside the app's control.
- Times out a connection attempt after 4 seconds, verifies Windows reports the profile connected, and exposes cancellation through the close and change-sign-in controls. Initial connection failures stop automatic retries so students can correct sign-in details before trying again.

The first sign-in should use the student email format from the NMU guide (for example, `s123456789@mandela.ac.za`). Use **Change student sign-in** if the password changes.

## Build and run

Requirements: Windows 10 or 11, the .NET 8 SDK, and the .NET 8 Windows Desktop Runtime.

From PowerShell:

```powershell
dotnet build .\NMUVpn.csproj -c Release
dotnet run --project .\NMUVpn.csproj
```

The VPN profile and automatic-start entry are created for the signed-in Windows user, so the app does not require administrator privileges for its normal setup.

## PowerShell connection script

Run `.\Connect-MandelaVpn.ps1` to configure the current user's VPN profile, securely prompt for and save the student sign-in, disconnect other active Windows VPN profiles, and connect. The dial attempt is limited to 4 seconds by default. Use `-TimeoutSeconds` to override the limit, `-KeepOtherVpnConnections` to leave other Windows VPN profiles alone, or `-Disconnect` to disconnect Mandela VPN. Third-party VPN clients that do not use Windows VPN profiles are outside the script's control.

The script uses Windows' RAS credential API and does not put the password on a command line. A C++ helper is not included because it would not accelerate Windows' VPN negotiation.

## Local data

`%APPDATA%\StartToday\NMUVpn\settings.json` contains the student email address only. The password is saved by the Windows VPN/RAS credential store for the current Windows account.
