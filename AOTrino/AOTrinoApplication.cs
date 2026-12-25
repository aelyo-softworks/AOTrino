namespace AOTrino;

// the AOTrino application: a composition app plus the WebView2 + WebRoot bootstrap.
// owns the per-app services (Paths, WebRoot) so the SDK exposes no process-global static state.
public partial class AOTrinoApplication : CompositionApplication
{
    // transparent, so the page paints its own background through the composition surface.
    private const string _defaultBackgroundColor = "00000000";
    private const int _webView2MissingExitCode = 1;
    private const int _unsupportedWindowsExitCode = 2;

    // where the WebView2 runtime installer puts each version, under Program Files, or LocalAppData for a per-user install.
    private const string _webView2RuntimesFolder = @"Microsoft\EdgeWebView\Application";
    private const string _webView2ExecutableName = "msedgewebview2.exe";
    private const string _webView2LibraryFolderName = "EBWebView";
    private const string _webView2LibraryName = "EmbeddedBrowserWebView.dll";

    // AOTrino renders into a Windows.UI.Composition tree pumped by a WindowsDispatcherQueueController (CreateDispatcherQueueController, coremessaging.dll),
    // all Windows 10 and later.
    // On Windows 7/8/8.1 the very first of those calls faults in the base application constructor with "the procedure entry point ...
    // could not be located", before any AOTrino code runs.
    // That's why the check below is a module initializer and not a constructor hook like CheckWebView2Runtime: it has to run before that constructor.
    private static readonly Version _minimumWindowsVersion = new(10, 0);

    // https://developer.microsoft.com/microsoft-edge/webview2/ evergreen bootstrapper
    public const string WebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    public AOTrinoApplication(Assembly? appAssembly = null, string? browserExecutableFolder = null)
    {
        // continuations after 'await' resume on the window message loop.
        WindowSynchronizationContext.Install();

        CheckErrorReporting();

        // a pinned WebView2 runtime (Fixed Version) has to be known here, not merely set as a property afterwards:
        // the runtime check below must validate the runtime the app will actually use. see BrowserExecutableFolder.
        BrowserExecutableFolder = browserExecutableFolder;

        var assembly = appAssembly ?? Assembly.GetEntryAssembly() ?? typeof(AOTrinoApplication).Assembly;
        Paths = CreatePaths() ?? throw new InvalidOperationException($"CreatePaths returned null for assembly {assembly.FullName}");
        WebRoot = CreateWebRoot(assembly, Paths) ?? throw new InvalidOperationException($"CreateWebRoot returned null for assembly {assembly.FullName} and paths {Paths}");

        // the native WebView2 loader is embedded in the AOTrino assembly (this one), the matching architecture is extracted.
        WebView2Utilities.Initialize(typeof(AOTrinoApplication).Assembly);

        // no AOTrino app can run without a WebView2 runtime, this closes the process if it's missing (overridable).
        // detect the runtime the app will actually use, the pinned folder when one is set and present, else the evergreen runtime.
        // the missing folder fallback mirrors WebViewWindow (which logs the warning),
        // so a fixed-version app on a machine that also lacks evergreen isn't wrongly rejected at startup.
        var runtimeFolder = BrowserExecutableFolder;
        if (!string.IsNullOrWhiteSpace(runtimeFolder) && !Directory.Exists(runtimeFolder))
        {
            runtimeFolder = null;
        }

        var version = WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString(runtimeFolder);

        // the loader finds no runtime when its registration is missing although the runtime is on disk, as in Windows Sandbox,
        // see https://github.com/MicrosoftEdge/WebView2Feedback/issues/5697.
        if (string.IsNullOrWhiteSpace(version) && runtimeFolder == null && FindUnregisteredWebView2Runtime() is { } unregisteredFolder)
        {
            version = WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString(unregisteredFolder);
            if (!string.IsNullOrWhiteSpace(version))
            {
                BrowserExecutableFolder = unregisteredFolder;
                TraceInfo($"WebView2 runtime is not registered, using the one in {unregisteredFolder}, version {version}.");
            }
        }

        CheckWebView2Runtime(version);
        WebView2Version = version!;

        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", _defaultBackgroundColor);
        _ = WebRoot.EnsureFilesAsync();
    }

    public static new AOTrinoApplication? Current => Application.Current as AOTrinoApplication;

    public AOTrinoPaths Paths { get; }
    public WebRoot WebRoot { get; }

    // the installed WebView2 runtime version, guaranteed present (the app cannot start otherwise).
    public string WebView2Version { get; }

    // the folder of a specific WebView2 runtime to use instead of the machine's evergreen one, the "Fixed Version" distribution.
    // it pins the browser engine so it can't change under the app,
    // at the cost of shipping ~150 MB per architecture and taking on security updates yourself.
    // null (the default) uses evergreen.
    // the constructor sets it when evergreen is on disk but not registered, as in Windows Sandbox, see FindUnregisteredWebView2Runtime.
    // Prefer the constructor's browserExecutableFolder parameter: a value set here after construction is used by windows,
    // but the startup runtime check has already run against evergreen, so it won't validate the pinned runtime.
    // WebView2 also honours the WEBVIEW2_BROWSER_EXECUTABLE_FOLDER environment variable when this is null.
    // See docs/SECURITY.md.
    public string? BrowserExecutableFolder { get; set; }

    // the AOTrino SDK version (this assembly).
    public string AOTrinoVersion { get; } = typeof(AOTrinoApplication).Assembly.GetInformationalVersion()!;

    protected virtual AOTrinoPaths CreatePaths() => new(Assembly.GetEntryAssembly() ?? typeof(AOTrinoApplication).Assembly);
    protected virtual WebRoot CreateWebRoot(Assembly assembly, AOTrinoPaths paths) => new(assembly, paths);

    // application-level tracing. default forwards to DirectN's static Application.Trace*;
    // override to redirect logs (file, telemetry, on-screen console, ...). captured JS console output routes here.
    public new void TraceInfo(object? message = null, [CallerMemberName] string? methodName = null) => Trace(TraceLevel.Info, message, methodName);
    public new void TraceWarning(object? message = null, [CallerMemberName] string? methodName = null) => Trace(TraceLevel.Warning, message, methodName);
    public new void TraceError(object? message = null, [CallerMemberName] string? methodName = null) => Trace(TraceLevel.Error, message, methodName);
    public new void TraceVerbose(object? message = null, [CallerMemberName] string? methodName = null) => Trace(TraceLevel.Verbose, message, methodName);
    public virtual new void Trace(TraceLevel level, object? message = null, [CallerMemberName] string? methodName = null) => Application.Trace(level, message, methodName);

    // errors are reported in a task dialog, and TaskDialogIndirect only exists in comctl32 version 6,
    // which a process only gets from a manifest, and AOTrino ships one in build\AOTrino.app.manifest.
    // so this is about apps that bring their own manifest and leave Common-Controls out of it.
    // without it the first error dies inside the error reporter,
    // and what the user is shown is "Unable to find an entry point named 'TaskDialogIndirect'",
    // a complaint about the messenger, while the actual exception is only in the trace.
    // so: check once, up front, and if the dialog can't work, report through MessageBox instead.
    // the manifest is still the fix, this just makes the app say what went wrong while you find that out.
    protected virtual void CheckErrorReporting()
    {
        if (IsTaskDialogAvailable())
            return;

        TraceWarning("comctl32 version 6 is not active: this application's manifest doesn't reference Microsoft.Windows.Common-Controls 6.0.0.0. Errors will be reported in a plain message box, and the UI is not visual-styled.");
        ShowFatalErrorFunc = ShowFatalErrorWithoutTaskDialog;
    }

    // comctl32 v6 exports TaskDialogIndirect, 5.82 (what an unmanifested process gets) doesn't.
    // LoadLibrary rather than GetModuleHandle: at this point in startup nothing has needed comctl32 yet,
    // and the activation context decides which version this resolves to.
    private static bool IsTaskDialogAvailable()
    {
        var module = DirectNFunctions.LoadLibraryW(PWSTR.From("comctl32.dll"));
        if (module.Value == 0)
            return false;

        using var procName = new Pstr("TaskDialogIndirect");
        return DirectNFunctions.GetProcAddress(module, procName) != 0;
    }

    private static bool ShowFatalErrorWithoutTaskDialog(HWND hwnd)
    {
        var errors = GetErrors(true);
        if (errors.Count == 0)
            return false;

        var text = string.Join(Environment.NewLine + Environment.NewLine, errors.Select(e => e.GetInterestingExceptionMessage()));
        MessageBox.Show(hwnd, text, GetTitle(hwnd), MESSAGEBOX_STYLE.MB_ICONSTOP);
        return true;
    }

    // called at startup with the detected WebView2 runtime version (null/empty when absent).
    // default behavior: show a task dialog with a download link, then force-close the process.
    // override to change how a missing runtime is handled.
    protected virtual void CheckWebView2Runtime(string? version)
    {
        if (!string.IsNullOrWhiteSpace(version))
            return;

        // invariant English on purpose: Res is for what the user reads (the dialog below), not for the log.
        // a trace line that changes with the machine's locale is one support can't grep for.
        TraceInfo("WebView2 runtime not found.");
        ShowWebView2DownloadDialog();
        Environment.Exit(_webView2MissingExitCode);
    }

    // called at startup when the loader finds no runtime, returns the newest runtime folder on disk for this process, or null.
    // a runtime folder is a version folder holding the WebView2 executable and the library for this process architecture,
    // Edge's own version folders carry the library but not the executable, so only WebView2 runtime folders qualify.
    protected virtual string? FindUnregisteredWebView2Runtime()
    {
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), _webView2RuntimesFolder),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), _webView2RuntimesFolder),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _webView2RuntimesFolder),
        ];

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;

                var folder = Directory.EnumerateDirectories(root)
                    .Select(directory => new { Path = directory, Version = Version.TryParse(Path.GetFileName(directory), out var version) ? version : null })
                    .Where(candidate => candidate.Version != null
                        && File.Exists(Path.Combine(candidate.Path, _webView2ExecutableName))
                        && File.Exists(Path.Combine(candidate.Path, _webView2LibraryFolderName, architecture, _webView2LibraryName)))
                    .OrderByDescending(candidate => candidate.Version)
                    .FirstOrDefault()?.Path;

                if (folder != null)
                    return folder;
            }
            catch (Exception ex)
            {
                TraceWarning($"WebView2 runtimes in {root} can't be listed: {ex.Message}");
            }
        }

        return null;
    }

    private void ShowWebView2DownloadDialog()
    {
        unsafe
        {
            delegate* unmanaged<HWND, uint, WPARAM, LPARAM, nint, HRESULT> callback = &TaskDialogCallback;
            var td = new TaskDialog
            {
                Title = Paths.AppTitle,
                MainIcon = new HICON { Value = TaskDialog.TD_WARNING_ICON },
                Flags = TASKDIALOG_FLAGS.TDF_ENABLE_HYPERLINKS,
                MainInstruction = Res.WebView2NotFound,
                Content = string.Format(Res.WebView2Link, WebView2DownloadUrl),
                Callback = (nint)callback,
            };
            td.Show(HWND.Null, false);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = nameof(TaskDialogCallback))]
    private static HRESULT TaskDialogCallback(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam, nint lpRefData)
    {
        if (msg == (uint)TASKDIALOG_NOTIFICATIONS.TDN_HYPERLINK_CLICKED)
        {
            Process.Start(new ProcessStartInfo { UseShellExecute = true, FileName = WebView2DownloadUrl });
            return DirectNConstants.E_FAIL;
        }
        return DirectNConstants.S_OK;
    }

    // runs before the first access to any AOTrino type,
    // so before the base constructor that would otherwise fault on a Windows 10-only composition API,
    // and turns an unsupported Windows into a readable message instead of a missing-entry-point dialog.
    // See _minimumWindowsVersion above for why it must be this early.
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "deliberate: this is the earliest managed hook, and it must run before the base application constructor reaches a Windows 10-only composition API. a constructor check would already be too late.")]
    internal static void CheckSupportedWindowsVersion()
    {
        // Environment.OSVersion reports the true version (RtlGetVersion) on modern .NET, manifest or not.
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version >= _minimumWindowsVersion)
            return;

        // invariant English on purpose (like the WebView2 log): the dialog is what gets localized, not the trace.
        Application.Trace(TraceLevel.Error, $"Windows {Environment.OSVersion.Version} is not supported; {_minimumWindowsVersion} or later is required.");

        try
        {
            ShowUnsupportedWindowsDialog();
        }
        catch
        {
            // a throwing module initializer becomes a TypeInitializationException, which is exactly the opaque failure this method exists to prevent.
            // exiting is the point, the dialog is best-effort.
        }
        Environment.Exit(_unsupportedWindowsExitCode);
    }

    private static void ShowUnsupportedWindowsDialog()
    {
        var title = GetTitle(HWND.Null);
        var instruction = Res.WindowsVersionNotSupported;
        var content = string.Format(Res.WindowsVersionNotSupportedDetail, Environment.OSVersion.VersionString);

        // a task dialog like the WebView2 one when comctl32 v6 is active (AOTrino's manifest provides it, and even Windows 7 has the DLL).
        // a plain message box otherwise, so the message still gets through.
        if (IsTaskDialogAvailable())
        {
            var td = new TaskDialog
            {
                Title = title,
                MainIcon = new HICON { Value = TaskDialog.TD_ERROR_ICON },
                MainInstruction = instruction,
                Content = content,
            };
            td.Show(HWND.Null, false);
            return;
        }

        MessageBox.Show(HWND.Null, instruction + Environment.NewLine + Environment.NewLine + content, title, MESSAGEBOX_STYLE.MB_ICONSTOP);
    }
}
