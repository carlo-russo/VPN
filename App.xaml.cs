using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace NMUVpn;

public partial class App : System.Windows.Application
{
    private const string StartupMutexName = @"Local\NMUVpn_Startup";

    private void OnStartup(object sender, StartupEventArgs e)
    {
        using var startupMutex = new Mutex(false, StartupMutexName);
        var ownsStartupMutex = false;
        try
        {
            try
            {
                ownsStartupMutex = startupMutex.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                ownsStartupMutex = true;
            }

            if (!ownsStartupMutex)
            {
                throw new InvalidOperationException("Another NMU VPN launch is still initializing. Try again shortly.");
            }

            StopExistingInstances();
        }
        catch (InvalidOperationException exception)
        {
            System.Windows.MessageBox.Show(
                exception.Message,
                "NMU VPN could not start",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        finally
        {
            if (ownsStartupMutex)
            {
                startupMutex.ReleaseMutex();
            }
        }

        var startHidden = e.Args.Any(argument =>
            string.Equals(argument, "--startup", StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow(startHidden);
        MainWindow = window;
        window.Show();
    }

    private static void StopExistingInstances()
    {
        var currentProcessId = Environment.ProcessId;
        foreach (var process in Process.GetProcessesByName("NMUVpn"))
        {
            using (process)
            {
                if (process.Id == currentProcessId)
                {
                    continue;
                }

                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    continue;
                }
                catch (Win32Exception exception)
                {
                    throw new InvalidOperationException(
                        $"Could not stop an older NMU VPN process (PID {process.Id}): {exception.Message}",
                        exception);
                }

                if (!process.WaitForExit(TimeSpan.FromSeconds(5)))
                {
                    throw new InvalidOperationException(
                        $"An older NMU VPN process (PID {process.Id}) did not stop in time.");
                }
            }
        }
    }
}
