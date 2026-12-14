using WindowsTrayApp;

// One tray icon per signed-in user. "Local\" scopes both names to this logon session, so each user on a shared server still gets their own tray.
const string MutexName      = @"Local\WindowsProxyServices.Tray";
const string ActivateSignal = @"Local\WindowsProxyServices.Tray.Activate";

using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirstInstance);
if (!isFirstInstance)
{
    // Already running: ask that instance to show itself, then exit without adding a second icon.
    if (EventWaitHandle.TryOpenExisting(ActivateSignal, out var signal))
        using (signal) signal.Set();
    return;
}

using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignal);

Application.SetHighDpiMode(HighDpiMode.SystemAware);
Application.EnableVisualStyles();
Application.SetCompatibleTextRenderingDefault(false);
Application.Run(new TrayApplicationContext(activate));
GC.KeepAlive(mutex);
