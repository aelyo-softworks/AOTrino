namespace AOTrino;

// hosting-agnostic WebView2 window base.
// it owns the environment, the WebView, navigation, host objects, scripts, the shared-buffer transport and all window/input plumbing,
// everything except HOW the WebView is hosted.
// the two hosting models are concrete subclasses:
// * CompositionWebViewWindow (the WebView is one visual in a Windows.UI.Composition tree).
// * HwndWebViewWindow (the WebView is a classic child window).
// the only differences are CreateController (below), input forwarding and the window's redirection style.
public abstract partial class WebViewWindow : D3D11SwapChainWindow
{
    private readonly bool[] _capturedButtons = new bool[Enum.GetNames<MouseButton>().Length];
    private readonly Dictionary<ulong, NavigationEventArgs> _navigationEvents = [];
    // pointer ids whose gesture started over the WebView, read by the composition host to keep forwarding them.
    private protected readonly HashSet<uint> _pointerIdsStartingInWebView = [];
    private ComObject<ICoreWebView2Environment12>? _environment;
    private ComObject<ICoreWebView2_17>? _webView;
    private ICoreWebView2Controller? _baseController; // the controller as its common base type (bounds/focus), owned/disposed by the subclass.
    private bool _mouseTracking;
    private bool _hostObjectHelperInstalled;
    private bool _sharedRuntimeReady;
    private ulong _lastPointerDownTime;
    private int _lastPointerDownPositionX = int.MinValue;
    private int _lastPointerDownPositionY = int.MinValue;
    private CoreWebView2Events? _webViewEvents;
    private CoreWebView2ControllerEvents? _controllerEvents;
    private bool _navigationErrorShown;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private long _lastProcessRecoveryTimestamp;
    private bool _fullScreen;
    private WINDOW_STYLE _fullScreenRestoreStyle;
    private WINDOWPLACEMENT _fullScreenRestorePlacement;
    private FileDropTarget? _dropTarget;
    // keep them alive for the window's lifetime.
    private readonly List<DispatchObject> _hostObjects = [];
    private WebViewHostObjectHelper? _hostObjectHelper;

    public event EventHandler<MouseEventArgs>? MouseMove;
    public event EventHandler<MouseEventArgs>? MouseLeave;
    public event EventHandler<MouseEventArgs>? MouseHover;
    public event EventHandler<MouseWheelEventArgs>? MouseWheel;
    public event EventHandler<MouseButtonEventArgs>? MouseButtonDown;
    public event EventHandler<MouseButtonEventArgs>? MouseButtonUp;
    public event EventHandler<MouseButtonEventArgs>? MouseButtonDoubleClick;
    public event EventHandler<PointerActivateEventArgs>? PointerActivate;
    public event EventHandler<PointerEnterEventArgs>? PointerEnter;
    public event EventHandler<PointerLeaveEventArgs>? PointerLeave;
    public event EventHandler<PointerWheelEventArgs>? PointerWheel;
    public event EventHandler<PointerPositionEventArgs>? PointerUpdate;
    public event EventHandler<PointerContactChangedEventArgs>? PointerContactChanged;
    public event EventHandler<KeyEventArgs>? KeyDown;
    public event EventHandler<KeyEventArgs>? KeyUp;
    public event EventHandler<KeyPressEventArgs>? KeyPress;
    public event EventHandler? MonitorChanged;
    public event EventHandler<NavigationEventArgs>? NavigationStarting;
    public event EventHandler<NavigationEventArgs>? NavigationCompleted;
    // raw JSON of messages posted from the page (window.__aotrino.post / chrome.webview.postMessage).
    public event EventHandler<ValueEventArgs<string>>? WebMessageJsonReceived;
    // files dropped on the window from Explorer, with their real paths. see AcceptsFileDrops.
    public event EventHandler<FileDropEventArgs>? FilesDropped;

    protected WebViewWindow(
        string? title = null,
        WINDOW_STYLE style = WINDOW_STYLE.WS_THICKFRAME,
        WINDOW_EX_STYLE extendedStyle = 0,
        RECT? rect = null)
        : base(title, style: style, extendedStyle: extendedStyle, rect: rect)
    {
        InvalidateOnTick = false; // the WebView renders itself, we don't tick a swap chain.

        MonitorHandle = DirectNFunctions.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL);
        if (IsFullScreen)
        {
            SetCorner(DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND);
        }
        else
        {
            SetCorner(DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND);
        }

        var options = GetEnvironmentOptions();

        // browserExecutableFolder:
        // * null uses the evergreen runtime installed on the machine.
        // * a path points at a specific bundled WebView2 runtime ("Fixed Version").
        // see GetBrowserExecutableFolder.
        var browserFolder = GetBrowserExecutableFolder();
        if (!string.IsNullOrWhiteSpace(browserFolder) && !Directory.Exists(browserFolder))
        {
            AOTrinoApplication.Current?.TraceWarning($"WebView2 fixed-version runtime folder '{browserFolder}' was not found, using the evergreen runtime instead.");
            browserFolder = null;
        }

        using var browserFolderStr = new Pwstr(string.IsNullOrWhiteSpace(browserFolder) ? null : browserFolder);
        using var userDataFolderStr = new Pwstr(AOTrinoApplication.Current?.Paths.WebView2UserDataPath);
        WebView2.Functions.CreateCoreWebView2EnvironmentWithOptions(browserFolderStr, userDataFolderStr, options!,
            new CoreWebView2CreateCoreWebView2EnvironmentCompletedHandler((result, envObj) =>
            {
                try
                {
                    options?.Dispose();
                    var env3 = (ICoreWebView2Environment12)envObj;
                    _environment = new ComObject<ICoreWebView2Environment12>(env3);

                    // the one hosting-specific step: create the composition or HWND controller.
                    // the subclass sets the WebView + base controller (SetWebViewController) then calls onReady.
                    CreateController(env3, () =>
                    {
                        WireNavigationEvents();
                        WireControllerEvents();
                        ApplySettings(); // before ControllerCreated, which is where an app navigates.
                        RegisterFileDrops();
                        ControllerCreated();
                    });
                }
                catch (Exception ex)
                {
                    Application.AddError(ex, true);
                }
            })).ThrowOnError();
    }

    protected override bool NeedsSwapChain => false;
    protected virtual bool ForcesGarbageCollectionOnF11 => _forcesGarbageCollectionOnF11;

    // true keeps the Windows caption and borders, for a page that draws no caption of its own, a hosted web site for instance.
    // it is read while the window is being created, so an override cannot depend on anything the derived constructor sets.
    protected virtual bool HasSystemFrame => false;

    // a process that fails again this soon after a recovery is not going to be cured by another one.
    protected virtual TimeSpan ProcessRecoveryLoopWindow => TimeSpan.FromSeconds(30);

    protected ComObject<ICoreWebView2_17>? WebView => _webView;
    protected ComObject<ICoreWebView2Environment12>? Environment => _environment;
    protected ICoreWebView2Controller? BaseController => _baseController;

    // for SharedBuffer (same assembly) to reach the environment/webview without exposing them publicly.
    internal ComObject<ICoreWebView2Environment12>? SharedEnvironment => _environment;
    internal ComObject<ICoreWebView2_17>? SharedWebView => _webView;

    // whether Explorer may drop files on this window.
    //
    // off by default, because registering a drop target changes what the cursor does over the whole window,
    // and a window that would ignore a drop should not invite one.
    // a window that turns it on handles OnFilesDropped, or subscribes to FilesDropped, and gets real paths:
    // an HTML5 drop in the page gives a File, its bytes and its name, and never where it came from.
    protected virtual bool AcceptsFileDrops => false;

    // what this window would do with what is being dragged over it, out of what the source allows.
    // copy by default, which is what Explorer offers for a file dragged to another program.
    // override to refuse some drags, return DROPEFFECT_NONE and the cursor says so before the button is released.
    protected internal virtual DROPEFFECT GetFileDropEffect(DROPEFFECT allowedEffects) => allowedEffects.HasFlag(DROPEFFECT.DROPEFFECT_COPY) ? DROPEFFECT.DROPEFFECT_COPY : DROPEFFECT.DROPEFFECT_NONE;

    protected internal virtual void OnFilesDropped(FileDropEventArgs e) => FilesDropped?.Invoke(this, e);

    // registered once the controller exists rather than in the constructor, so that AcceptsFileDrops is read
    // after the deriving class has finished constructing itself and its override can depend on its own fields.
    private void RegisterFileDrops()
    {
        if (!AcceptsFileDrops)
            return;

        try
        {
            // OLE rather than plain COM: RegisterDragDrop needs the OLE apartment.
            // it is reference counted, so asking for it on a thread that already has it costs nothing.
            DirectNFunctions.OleInitialize(0);
            var target = new FileDropTarget(this);
            DirectNFunctions.RegisterDragDrop(Handle, target).ThrowOnError();
            _dropTarget = target;
        }
        catch (Exception ex)
        {
            // a window that cannot accept drops is still a window, it just does not light up for one.
            AOTrinoApplication.Current?.TraceWarning($"File drops could not be enabled: {ex.Message}");
        }
    }

    public HMONITOR MonitorHandle { get; private set; }
    public bool IsFullScreen => _fullScreen || GetFullScreenBounds() == WindowRect;

    // F11 and Alt+Enter switch the window to full screen and back. Off by default, F11 then keeps its diagnostic role.
    public virtual bool AreFullScreenShortcutsEnabled { get; set; }

    // the window follows a page that enters or leaves full screen through the Fullscreen API, a video or a game.
    // Off by default, the page then only fills the window.
    public virtual bool FollowsPageFullScreen { get; set; }

    // a renderer that dies gets its page reloaded, and a browser process that dies gets the application restarted.
    // Off leaves the window as WebView2 leaves it, blank.
    public virtual bool RecoversFromProcessFailure { get; set; } = true;
    public virtual bool CanChangeCursor { get; set; } = true;
    public virtual bool SendDoubleClicks { get; set; } // WebView2 doesn't seem to care (chrome uses UP & DOWN events by itself).

    // WebView2 ships with the behaviours of a browser, because it is one.
    // Most of them are wrong in an app window, where there is no address bar to explain them and nothing for them to act on:
    // Reload on a page that is the app itself reads as the app resetting, and View source offers to show a user the
    // front end of the program they are running.
    // So the defaults here are the ones an app wants, and a window that really is a browser turns them back on,
    // which is what AOTrinoWindow does for NavigationMode.Web.
    //
    // Each is a separate virtual so a window can change one without knowing any COM, and ConfigureSettings below
    // is the escape hatch for everything not surfaced here.

    // the right-click menu, with Back, Reload, Save as and View source. an app that wants a context menu
    // almost always wants its own, in the page.
    protected virtual bool AreDefaultContextMenusEnabled => false;

    // the little strip that appears over the bottom left corner with the target of the link under the pointer.
    protected virtual bool IsStatusBarEnabled => false;

    // F12, and the context menu entry when that is enabled.
    // left on, because being able to open the tools on a window that misbehaves is worth more during development
    // than hiding them is worth in a shipped app, and an app that disagrees sets this to false.
    protected virtual bool AreDevToolsEnabled =>
#if DEBUG
        true;
#else
        false;
#endif

    // Ctrl+R and F5 to reload, Ctrl+P to print, Ctrl+F to find, and the rest of the browser's own keys.
    // off, because reloading an app window is not a thing the app asked to support: state in the page is lost
    // and it looks like a crash. this leaves editing keys, Ctrl+C and Ctrl+V and so on, untouched.
    protected virtual bool AreBrowserAcceleratorKeysEnabled => false;

    // the browser's own failure page. off, because AOTrino replaces it with one that speaks about the app
    // rather than about a web site, see GetNavigationErrorPage. Leaving it on shows Edge's page first,
    // for as long as it takes the replacement to navigate, which reads as a flicker of something being wrong.
    protected virtual bool IsBuiltInErrorPageEnabled => false;


    // when a navigation fails the WebView shows the browser's own failure page, which is written for someone
    // browsing the web: it says a site cannot be reached and offers to retry.
    // in an app whose content is embedded in its own executable that is misleading in both halves,
    // there is no site, and retrying cannot help. ERR_FILE_NOT_FOUND on a page nobody typed reads as a broken app
    // rather than as what it nearly always is, which is content that was never embedded.
    //
    // set this to false to keep the browser's page, which is what a window that browses the real web wants.
    protected virtual bool ReplacesNavigationErrorPage => true;

    // create the WebView2 controller (composition or HWND). the implementation must, once its controller is ready,
    // call SetWebViewController(controller, coreWebView2) and then invoke onControllerReady.
    protected abstract void CreateController(ICoreWebView2Environment12 environment, Action onControllerReady);

    // forward a mouse event to a composition-hosted WebView (which gets no OS input).
    // the HWND host leaves this a no-op, its child window receives input directly.
    protected virtual void ForwardMouseInput(COREWEBVIEW2_MOUSE_EVENT_KIND kind, COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS keys, uint data, POINT point) { }

    // forward a pointer event to a composition-hosted WebView. return true if handled (consumed). HWND: no-op.
    protected virtual bool TryForwardPointerInput(uint msg, WPARAM wParam, LPARAM lParam) => false;

    protected virtual bool ExcludeFromCapture() => DirectNFunctions.SetWindowDisplayAffinity(Handle, WINDOW_DISPLAY_AFFINITY.WDA_EXCLUDEFROMCAPTURE);

    // called by a subclass from CreateController once its controller and core WebView are available.
    protected void SetWebViewController(ICoreWebView2Controller controller, ICoreWebView2 webView)
    {
        _baseController = controller;
        _webView = new ComObject<ICoreWebView2_17>(webView);
    }

    // stop routing bounds/focus to the controller. a subclass MUST call this before disposing its controller,
    // because disposing it raises teardown focus/size messages that would otherwise hit a disposed COM object.
    protected void DetachController()
    {
        Interlocked.Exchange(ref _controllerEvents, null)?.Dispose();
        _baseController = null;
    }

    private void WireNavigationEvents()
    {
        var webView = _webView;
        if (webView == null)
            return;

        _webViewEvents = new CoreWebView2Events(webView);
        _webViewEvents.NavigationStarting += (sender, args) =>
        {
            var id = args.NavigationId;
            var e = new NavigationEventArgs(id, args.Uri ?? string.Empty, args.IsUserInitiated, args.IsRedirected);
            _navigationEvents[id] = e;

            OnNavigationStarting(this, e);
            if (e.Cancel)
            {
                args.Cancel = true;
            }
        };

        _webViewEvents.NavigationCompleted += (sender, args) =>
        {
            var id = args.NavigationId;
            var status = args.WebErrorStatus;
            var success = args.IsSuccess;
            if (_navigationEvents.TryGetValue(id, out var e))
            {
                e.Type = NavigationEventType.NavigationCompleted;
                e.WebErrorStatus = status;
                e.IsSuccess = success;

                _navigationEvents.Remove(id);
                OnNavigationCompleted(this, e);

                if (e.IsSuccess)
                {
                    _navigationErrorShown = false;
                }
                else
                {
                    ReplaceNavigationErrorPage(e);
                }
            }
        };

        _webViewEvents.ContainsFullScreenElementChanged += (sender, args) =>
        {
            if (FollowsPageFullScreen)
            {
                SetFullScreen(_webView?.ContainsFullScreenElement == true);
            }
        };

        _webViewEvents.ProcessFailed += (sender, args) => OnProcessFailed(args.ProcessFailedKind);
    }

    protected virtual void OnProcessFailed(COREWEBVIEW2_PROCESS_FAILED_KIND kind)
    {
        if (!RecoversFromProcessFailure)
            return;

        switch (kind)
        {
            case COREWEBVIEW2_PROCESS_FAILED_KIND.COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED:
                var now = Stopwatch.GetTimestamp();
                var looping = _lastProcessRecoveryTimestamp != 0 && Stopwatch.GetElapsedTime(_lastProcessRecoveryTimestamp, now) < ProcessRecoveryLoopWindow;
                _lastProcessRecoveryTimestamp = now;
                if (looping)
                {
                    NavigateToString(GetProcessFailedPage(kind));
                }
                else
                {
                    ReloadAfterProcessFailure();
                }
                break;

            case COREWEBVIEW2_PROCESS_FAILED_KIND.COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED:
                // the WebView cannot be revived once its browser process is gone, only a new instance of the app gets a new one.
                if (Stopwatch.GetElapsedTime(_startTimestamp) >= ProcessRecoveryLoopWindow)
                {
                    RestartApplication();
                }

                Close();
                break;
        }
    }

    // override to go somewhere else than the page that was showing, back to a start page for instance.
    protected virtual void ReloadAfterProcessFailure() => _webView?.Object.Reload();

    // starts a new instance with no argument, what the first one was asked to open is not asked again.
    // override to release what a second instance would find taken, a single instance lock for instance, before calling the base.
    protected virtual void RestartApplication()
    {
        var path = System.Environment.ProcessPath;
        if (path == null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            AOTrinoApplication.Current?.TraceWarning($"The application could not be restarted: {ex.Message}");
        }
    }

    // shown when the renderer fails again right after a recovery. override to word it differently, or to return a page of your own.
    protected virtual string GetProcessFailedPage(COREWEBVIEW2_PROCESS_FAILED_KIND kind)
    {
        var url = _webView?.Source;
        return EmbeddedResource.Load("NavigationError.html")
            .Replace("{title}", Escape(Res.ProcessFailedTitle))
            .Replace("{message}", Escape(Res.ProcessFailedMessage))
            .Replace("{url}", Escape(string.IsNullOrEmpty(url) ? "(none)" : url))
            .Replace("{status}", Escape(kind.ToString()))
            .Replace("{hint}", string.Empty)
            .Replace("{app}", Escape(GetErrorPageFooter()));
    }

    // the entry assembly, not the application's own type, which is AOTrinoApplication itself
    // for the many apps that never subclass it, and would leave this saying AOTrino twice.
    private static string GetErrorPageFooter()
    {
        var version = typeof(WebViewWindow).Assembly.GetName().Version;
        var name = Assembly.GetEntryAssembly()?.GetName().Name;
        return string.IsNullOrEmpty(name) ? $"AOTrino {version}" : $"{name}, AOTrino {version}";
    }

    // keys pressed while the WebView has focus.
    // the host window's own key handling only fires when the host has focus, and most of the time it does not, the page does.
    // AcceleratorKeyPressed is how WebView2 hands the interesting keys, the F keys and the Ctrl combinations, back to the host so a shortcut works either way.
    private void WireControllerEvents()
    {
        var controller = _baseController;
        if (controller == null)
            return;

        _controllerEvents = new CoreWebView2ControllerEvents(controller);
        _controllerEvents.AcceleratorKeyPressed += (sender, args) =>
        {
            var kind = args.KeyEventKind;
            if (kind != COREWEBVIEW2_KEY_EVENT_KIND.COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN &&
                kind != COREWEBVIEW2_KEY_EVENT_KIND.COREWEBVIEW2_KEY_EVENT_KIND_SYSTEM_KEY_DOWN)
                return;

            if (TryHandleShortcut((VIRTUAL_KEY)args.VirtualKey))
            {
                // handled here, so the WebView does not also act on it.
                args.Handled = true;
            }
        };
    }

    // everything else on ICoreWebView2Settings, zoom, pinch zoom, swipe navigation, autofill, script dialogs.
    // cast to a later revision of the interface for the newer ones, they are all on the same object.
    protected virtual void ConfigureSettings(ICoreWebView2Settings settings)
    {
    }

    protected virtual void ApplySettings()
    {
        var webView = _webView;
        if (webView == null)
            return;

        try
        {
            using var settings = webView.Settings ?? throw new InvalidOperationException("The WebView2 settings are not available.");

            settings.AreDefaultContextMenusEnabled = AreDefaultContextMenusEnabled;
            settings.IsStatusBarEnabled = IsStatusBarEnabled;
            settings.AreDevToolsEnabled = AreDevToolsEnabled;
            settings.IsBuiltInErrorPageEnabled = IsBuiltInErrorPageEnabled;

            // the accelerator keys arrived in the third revision of this interface,
            // which is far older than the ICoreWebView2_17 this window already requires
            settings.AreBrowserAcceleratorKeysEnabled = AreBrowserAcceleratorKeysEnabled;

            ConfigureSettings(settings.Object);
        }
        catch (Exception ex)
        {
            AOTrinoApplication.Current?.TraceWarning($"The WebView settings could not be applied: {ex.Message}");
        }
    }

    // the folder of a specific WebView2 runtime to use instead of the machine's evergreen runtime "Fixed Version".
    // null (the default) uses evergreen. the default reads the application-wide settings.
    // override for a per-window choice.
    protected virtual string? GetBrowserExecutableFolder() => AOTrinoApplication.Current?.BrowserExecutableFolder;
    protected virtual RECT? GetCaptionRect() => null;
    protected virtual void ControllerCreated() { }
    protected virtual CoreWebView2EnvironmentOptions? GetEnvironmentOptions() => null;

    public virtual async Task NavigateToWebRootAsync()
    {
        var app = AOTrinoApplication.Current;
        if (app != null)
        {
            await app.WebRoot.EnsureFilesAsync();
        }

        var url = app?.WebRoot.IndexFilePath;
        if (!string.IsNullOrEmpty(url))
        {
            Navigate(url);
        }
    }

    public virtual RECT GetFullScreenBounds()
    {
        var monitor = GetMonitor(MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST)!;
        var bounds = monitor.Bounds;
        bounds = bounds.Inflate(1, 1, 1, 1); // work around a weird 1px gap that would otherwise appear on the right and bottom edges, probably due to some rounding issue in the DWM when using the exact monitor size.
        return bounds;
    }

    // covers the monitor with the client area and no frame, or puts the window back as it was, maximized included.
    public virtual void SetFullScreen(bool fullScreen)
    {
        if (fullScreen == _fullScreen)
            return;

        if (fullScreen)
        {
            var monitor = GetMonitor(MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            if (monitor == null)
                return;

            _fullScreenRestorePlacement.length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>();
            if (!DirectNFunctions.GetWindowPlacement(Handle, ref _fullScreenRestorePlacement))
                return;

            _fullScreenRestoreStyle = Style & WINDOW_STYLE.WS_OVERLAPPEDWINDOW;
            _fullScreen = true;
            Style &= ~WINDOW_STYLE.WS_OVERLAPPEDWINDOW;

            // a window with the Windows frame fits the monitor exactly, one without it needs the bounds this class already uses.
            var bounds = HasSystemFrame ? monitor.Bounds : GetFullScreenBounds();
            SetWindowPos(HWND.Null, bounds.left, bounds.top, bounds.Width, bounds.Height, SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
            SetCorner(DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND);
            return;
        }

        _fullScreen = false;
        Style |= _fullScreenRestoreStyle;
        DirectNFunctions.SetWindowPlacement(Handle, _fullScreenRestorePlacement);
        SetWindowPos(
            HWND.Null,
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
        SetCorner(DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND);
    }

    protected override bool OnFocusChanged(bool setOrKill)
    {
        if (setOrKill)
        {
            _baseController?.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
            return true;
        }
        return base.OnFocusChanged(setOrKill);
    }

    public virtual void MaximizeOrRestore()
    {
        if (IsZoomed)
        {
            Show(SHOW_WINDOW_CMD.SW_RESTORE);
        }
        else
        {
            Show(SHOW_WINDOW_CMD.SW_MAXIMIZE);
        }
    }

    public virtual void Navigate(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var webView = _webView ?? throw new InvalidOperationException();
        webView.Navigate(url);
    }

    public virtual void NavigateToString(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var webView = _webView ?? throw new InvalidOperationException();
        webView.NavigateToString(html);
    }

    // whether a uri is the app's own content rather than somewhere on the web,
    // which decides whether the page explains the app's own likely causes or simply reports what happened.
    protected virtual bool IsAppContentUri(string uri)
    {
        if (string.IsNullOrEmpty(uri))
            return false;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return false;

        return parsed.IsFile;
    }

    private void ReplaceNavigationErrorPage(NavigationEventArgs e)
    {
        // a cancelled navigation is not a failure worth a page. NavigationMode.Local cancels off-app navigations
        // by design, and a link that turns into a download completes the same way.
        // the flag is what keeps a failure of this page itself from replacing itself forever.
        if (!ReplacesNavigationErrorPage || _navigationErrorShown)
            return;

        if (e.WebErrorStatus == COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED)
            return;

        try
        {
            _navigationErrorShown = true;
            NavigateToString(GetNavigationErrorPage(e));
        }
        catch (Exception ex)
        {
            // failing to show the failure page leaves the browser's own, which is the thing this replaces,
            // so there is nothing to do but say so.
            AOTrinoApplication.Current?.TraceWarning($"The navigation error page could not be shown: {ex.Message}");
        }
    }

    // override to word it differently, or to return a page of your own.
    protected virtual string GetNavigationErrorPage(NavigationEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        var isApp = IsAppContentUri(e.Uri);
        var title = isApp ? "This app could not load its content." : "This page could not be opened.";
        var message = isApp
            ? "The window asked for a file that belongs to the app itself, and it was not there."
            : "The address could not be reached, so nothing was loaded into this window.";

        // the causes worth naming, because between them they are nearly every time this page is seen during development.
        var hint = isApp
            ? """
              <div class="hint">
                  <p>In an AOTrino app the front end is embedded in the executable and unpacked beside it at startup, so this usually means one of:</p>
                  <p>
                      the build embedded no front end, which happens when neither AOTrinoEmbedWebRoot nor AOTrinoBlazorProject is set,
                      or when the project they point at published nothing,<br />
                      the executable that ran is not the one that was just built, which happens when the build and the launch
                      use different configurations or platforms,<br />
                      or the start file is not called index.html, and a single page app also has to have a route that matches it.
                  </p>
              </div>
              """
            : string.Empty;

        var footer = GetErrorPageFooter();
        return EmbeddedResource.Load("NavigationError.html")
            .Replace("{title}", Escape(title))
            .Replace("{message}", Escape(message))
            .Replace("{url}", Escape(string.IsNullOrEmpty(e.Uri) ? "(none)" : e.Uri))
            .Replace("{status}", Escape(DescribeWebError(e.WebErrorStatus)))
            .Replace("{hint}", hint)
            .Replace("{app}", Escape(footer));
    }

    // the few statuses worth a sentence, and the enum name for the rest, which is more use than nothing
    // and keeps this from having to track every value WebView2 adds.
    protected static string DescribeWebError(COREWEBVIEW2_WEB_ERROR_STATUS status) => status switch
    {
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_UNKNOWN => "the file or address does not exist, ERR_FILE_NOT_FOUND is reported this way.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_HOST_NAME_NOT_RESOLVED => "the host name could not be resolved.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_SERVER_UNREACHABLE => "the server could not be reached.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_CANNOT_CONNECT => "the connection was refused.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_TIMEOUT => "the request timed out.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_DISCONNECTED => "the connection was lost.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED => "the connection was aborted.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_RESET => "the connection was reset.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_REDIRECT_FAILED => "the redirect could not be followed.",
        COREWEBVIEW2_WEB_ERROR_STATUS.COREWEBVIEW2_WEB_ERROR_STATUS_ERROR_HTTP_INVALID_SERVER_RESPONSE => "the server answered with something that is not valid HTTP.",
        _ => status.ToString(),
    };

    private static string Escape(string text) => System.Net.WebUtility.HtmlEncode(text);

    // registers a JS-callable host object: AddHostObject("dotnet", obj) exposes it as chrome.webview.hostObjects.dotnet (async) and chrome.webview.hostObjects.sync.dotnet (sync).
    // call after the controller is created (e.g. from AOTrinoWindow.RegisterHostObjects), before navigation.
    public virtual void AddHostObject(string name, DispatchObject hostObject)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(hostObject);
        var webView = _webView ?? throw new InvalidOperationException("The WebView2 controller is not ready yet.");

        EnsureHostObjectHelper(webView);
        _hostObjects.Add(hostObject);
        webView.AddHostObjectToScript(name, hostObject);
    }

    // full .NET Task / Task<T> support for host objects, via undocumented private WebView2 interfaces (best effort).
    private void EnsureHostObjectHelper(ComObject<ICoreWebView2_17> webView)
    {
        if (_hostObjectHelperInstalled)
            return;

        _hostObjectHelperInstalled = true;
        if (webView.As<ICoreWebView2PrivatePartial>() is { } partial)
        {
            _hostObjectHelper = new WebViewHostObjectHelper();
            partial.AddHostObjectHelper(_hostObjectHelper);
            DispatchObject.ContinueOnAsync = true;
            DispatchObject.OneStepInvoke = true;
        }
    }

    // creates a named shared-memory channel to the page (generic byte transport, .NET <-> JS).
    // write to the returned SharedBuffer.Pointer, read it in JS via window.__aotrino.getBuffer(name).
    // see AOTrino.Graphics for a Direct2D -> WebGL surface built on top of this.
    public virtual SharedBuffer CreateSharedBuffer(string name, SharedBufferAccess access = SharedBufferAccess.ReadOnly)
    {
        EnsureSharedRuntime();
        return new SharedBuffer(this, name, access);
    }

    // runs a script at the start of every document (and immediately on the current one).
    public virtual void AddStartupScript(string script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var webView = _webView ?? throw new InvalidOperationException("The WebView2 controller is not ready yet.");
        _ = AddScriptToExecuteOnDocumentCreatedAsync(webView, script);
        ExecuteScript(script, throwOnError: false);
    }

    private static async Task AddScriptToExecuteOnDocumentCreatedAsync(IComObject<ICoreWebView2> webView, string script)
    {
        try
        {
            await webView.AddScriptToExecuteOnDocumentCreatedAsync(script);
        }
        catch (Exception ex)
        {
            AOTrinoApplication.Current?.TraceWarning($"A startup script could not be added: {ex.Message}");
        }
    }

    // AddStartupScript from an embedded text resource (a .js file). keeps scripts out of C# string literals:
    // drop the file under the project's Scripts\ folder and pass its bare file name, e.g.
    // AddStartupScriptResource(typeof(MyWindow).Assembly, "BrowserChrome.js").
    public void AddStartupScriptResource(Assembly assembly, string resourceName) => AddStartupScript(EmbeddedResource.Load(assembly, resourceName));

    protected virtual void OnWebMessageJsonReceived(object sender, ValueEventArgs<string> json)
    {
        HandleWindowCommand(json.Value);
        HandlePageError(json.Value);
        WebMessageJsonReceived?.Invoke(this, json);
    }

    // an unhandled error in the page, forwarded by the injected runtime.
    // every AOTrino app gets this, because an app whose front end is embedded in the exe has no browser console for an error to land in.
    private void HandlePageError(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("__aotrino", out var kind) || kind.GetString() != "page-error")
                return;

            var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
            var stack = root.TryGetProperty("stack", out var s) ? s.GetString() : null;
            OnPageError(message ?? string.Empty, string.IsNullOrEmpty(stack) ? null : stack);
        }
        catch
        {
            // continue
        }
    }

    // where a page error arrives on the .NET side.
    // the default traces it, override to handle it differently, to show it in the app's own UI, or to swallow it.
    protected virtual void OnPageError(string message, string? stack)
    {
        var text = string.IsNullOrEmpty(stack) ? message : $"{message}{System.Environment.NewLine}{stack}";
        AOTrinoApplication.Current?.TraceError($"page error: {text}");
    }

    // starts a native window move (as if the title bar was grabbed). call while a mouse button is down,
    // e.g. from a JS drag region via window.__aotrino.dragWindow().
    public virtual void BeginDrag()
    {
        DirectNFunctions.ReleaseCapture();
        DirectNFunctions.SendMessageW(Handle, MessageDecoder.WM_NCLBUTTONDOWN, new WPARAM { Value = (nuint)HT.HTCAPTION }, new LPARAM());
    }

    // built-in window controls, driven from JS by window.__aotrino.dragWindow()/closeWindow()/minimizeWindow()/maximizeWindow()/setWindowTitle().
    private void HandleWindowCommand(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (!root.TryGetProperty("__aotrino", out var kind) || kind.GetString() != "window-command")
                return;

            if (!root.TryGetProperty("command", out var cmd))
                return;

            switch (cmd.GetString())
            {
                case "drag": BeginDrag(); break;
                case "close": Close(); break;
                case "minimize": Show(SHOW_WINDOW_CMD.SW_MINIMIZE); break;
                case "maximize": MaximizeOrRestore(); break;

                case "title":
                    if (root.TryGetProperty("title", out var title))
                    {
                        SetWindowTitleFromPage(title.GetString());
                    }
                    break;
            }
        }
        catch
        {
            // not a window command.
        }
    }

    // the Windows settings a page can't get from the web platform and can't afford to ask for.
    // deliberately tiny, and deliberately NOT an API surface: everything the browser already knows (theme,
    // reduced motion, DPI, locale, screen size, clipboard) stays the browser's job,
    // and everything an app wants (files, shell, dialogs) stays the app's, through a host object of its own.
    // this is only for values AOTrino's own front end needs, that Windows alone can answer.
    // it's injected with the runtime rather than exposed on a host object because a host call is async,
    // and the callers need it synchronously:
    // a drag region has to decide inside a mousedown whether the press is the second of a double-click, it cannot await.
    protected virtual string GetSystemJson() => $"{{\"doubleClickTimeMs\":{DirectNFunctions.GetDoubleClickTime()}}}";

    // this window's own caption text.
    // a page that draws its own title bar is drawing *this* window's caption, and it shouldn't have to be told twice what the window is called:
    // a hard-coded string in the markup drifts from the one Windows shows in the taskbar and Alt-Tab the first time either changes.
    protected virtual string GetWindowJson() => $"{{\"title\":{JsonSerializer.Serialize(Text ?? string.Empty, AOTrinoJsonContext.Default.String)}}}";

    // the other direction: the page names the window (window.__aotrino.setWindowTitle()).
    // a caption the page drew is still this window's name, so Windows has to hear about it too,
    // otherwise the bar says one thing and the taskbar, Alt-Tab and the thumbnails say another.
    // this level accepts it. deciding WHO may rename the window is policy, and policy lives one level up:
    // AOTrinoWindow refuses it in NavigationMode.Web. override to decorate the title, or to refuse it outright.
    protected virtual void SetWindowTitleFromPage(string? title)
    {
        if (title != null)
        {
            Text = title;
        }
    }

    protected virtual void EnsureSharedRuntime()
    {
        if (_sharedRuntimeReady)
            return;

        var events = _webViewEvents ?? throw new InvalidOperationException("The WebView2 controller is not ready yet.");
        _sharedRuntimeReady = true;

        // the generic __aotrino runtime, on every future document and the current one.
        AddStartupScript(SharedBuffer.Runtime);
        AddStartupScript($"window.__aotrino.system = {GetSystemJson()};");
        AddStartupScript($"window.__aotrino.window = {GetWindowJson()};");

        events.WebMessageReceived += (sender, args) =>
        {
            var text = args.WebMessageAsJson;
            if (!string.IsNullOrEmpty(text))
            {
                OnWebMessageJsonReceived(this, new ValueEventArgs<string>(text));
            }
        };
    }

    public virtual Task<T?> ExecuteScript<T>(string script, JsonTypeInfo<T> typeInfo, bool throwOnError = true)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var webView = _webView ?? throw new InvalidOperationException();
        return webView.ExecuteScript(script, typeInfo, throwOnError: throwOnError);
    }

    public virtual Task<string?> ExecuteScriptAsJson(string script, bool throwOnError = true)
    {
        ArgumentNullException.ThrowIfNull(script);
        var webView = _webView ?? throw new InvalidOperationException();
        return webView.ExecuteScriptAsJson(script, throwOnError);
    }

    public virtual HRESULT ExecuteScript(string script, bool throwOnError = true)
    {
        ArgumentNullException.ThrowIfNull(script);
        var webView = _webView ?? throw new InvalidOperationException();
        using var scriptStr = new Pwstr(script);
        return webView.Object.ExecuteScript(scriptStr, new CoreWebView2ExecuteScriptCompletedHandler((error, result) =>
        {
            if (error.IsError)
            {
                Application.AddError(new Exception("Script execution failed: " + error), true);
            }
        })).ThrowOnError(throwOnError);
    }

    protected virtual void OnPointerWheel(object? sender, PointerWheelEventArgs e) => PointerWheel?.Invoke(sender, e);
    protected virtual void OnPointerLeave(object? sender, PointerLeaveEventArgs e) => PointerLeave?.Invoke(sender, e);
    protected virtual void OnPointerEnter(object? sender, PointerEnterEventArgs e) => PointerEnter?.Invoke(sender, e);
    protected virtual void OnPointerActivate(object? sender, PointerActivateEventArgs e) => PointerActivate?.Invoke(sender, e);
    protected virtual void OnPointerUpdate(object? sender, PointerPositionEventArgs e) => PointerUpdate?.Invoke(sender, e);
    protected virtual void OnPointerContactChanged(object? sender, PointerContactChangedEventArgs e) => PointerContactChanged?.Invoke(sender, e);
    protected virtual void OnMouseMove(object? sender, MouseEventArgs e) => MouseMove?.Invoke(sender, e);
    protected virtual void OnMouseLeave(object? sender, MouseEventArgs e) => MouseLeave?.Invoke(sender, e);
    protected virtual void OnMouseHover(object? sender, MouseEventArgs e) => MouseHover?.Invoke(sender, e);
    protected virtual void OnMouseWheel(object? sender, MouseWheelEventArgs e) => MouseWheel?.Invoke(sender, e);
    protected virtual void OnMouseButtonDown(object? sender, MouseButtonEventArgs e) => MouseButtonDown?.Invoke(sender, e);
    protected virtual void OnMouseButtonUp(object? sender, MouseButtonEventArgs e) => MouseButtonUp?.Invoke(sender, e);
    protected virtual void OnMouseButtonDoubleClick(object? sender, MouseButtonEventArgs e) => MouseButtonDoubleClick?.Invoke(sender, e);
    protected virtual void OnKeyDown(object? sender, KeyEventArgs e)
    {
        KeyDown?.Invoke(sender, e);

        // this path is reached when the host window has focus.
        // when the WebView has focus the keys go to it, and the same shortcuts arrive through AcceleratorKeyPressed instead, see WireControllerEvents.
        // both call TryHandleShortcut, so F11 and F12 work regardless of which side has the keyboard.
        if (!e.Handled && TryHandleShortcut(e.Key))
        {
            e.Handled = true;
        }
    }

    // F11 and F12, from either the host window or the WebView.
    // returns true when it acted, which is what marks the key handled so it stops here and neither side processes it a second time.
    protected virtual bool TryHandleShortcut(VIRTUAL_KEY key)
    {
        // marked handled only when the tools were actually opened, since a window that kept the browser keys opens
        // them itself and handling it here as well would open two.
        if (key == VIRTUAL_KEY.VK_F12)
            return TryOpenDevTools();

        if (AreFullScreenShortcutsEnabled && (key == VIRTUAL_KEY.VK_F11 || (key == VIRTUAL_KEY.VK_RETURN && VIRTUAL_KEY.VK_MENU.IsPressed())))
        {
            SetFullScreen(!_fullScreen);
            return true;
        }

        // a diagnostic, not a feature: F11 forces a full collection, on demand.
        if (key == VIRTUAL_KEY.VK_F11 && ForcesGarbageCollectionOnF11)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            AOTrinoApplication.Current?.TraceInfo("F11: forced a full garbage collection.");
            return true;
        }

        return false;
    }

    // whether F11 forces a collection, see OnKeyDown.
    // Debug builds always, Release only with --f11gc, evaluated once because the command line does not change while the app runs.
    private static readonly bool _forcesGarbageCollectionOnF11 =
#if DEBUG
        true;
#else
        System.Environment.GetCommandLineArgs().Any(a => a.EqualsIgnoreCase("--f11gc"));
#endif

    // F12 is one of the browser accelerator keys, so an app window that turns those off, which is the default,
    // never receives it: AreDevToolsEnabled says the tools are allowed, the accelerator is what opens them,
    // and turning the accelerators off takes the second away without touching the first.
    // opening them here is what makes F12 work anyway, and it is the only way to have both.
    protected virtual bool TryOpenDevTools()
    {
        // a window that kept the browser keys opens them itself, doing it here as well would open two.
        if (!AreDevToolsEnabled || AreBrowserAcceleratorKeysEnabled)
            return false;

        var webView = _webView;
        if (webView == null)
            return false;

        webView.OpenDevToolsWindow();
        return true;
    }

    protected virtual void OnKeyUp(object? sender, KeyEventArgs e) => KeyUp?.Invoke(sender, e);
    protected virtual void OnKeyPress(object? sender, KeyPressEventArgs e) => KeyPress?.Invoke(sender, e);
    protected virtual void OnMonitorChanged(object? sender, EventArgs e) => MonitorChanged?.Invoke(sender, e);
    protected virtual void OnNavigationStarting(object? sender, NavigationEventArgs e) => NavigationStarting?.Invoke(sender, e);
    protected virtual void OnNavigationCompleted(object? sender, NavigationEventArgs e) => NavigationCompleted?.Invoke(sender, e);

    protected override void OnExitSizeMove(object? sender, EventArgs e)
    {
        base.OnExitSizeMove(sender, e);
        UpdateMonitor();
    }

    protected override void OnPositionChanged(object? sender, ValueEventArgs<WINDOWPOS> e)
    {
        base.OnPositionChanged(sender, e);
        UpdateMonitor();
    }

    protected override void OnPositionChanging(object? sender, ValueEventArgs<WINDOWPOS> e)
    {
        base.OnPositionChanging(sender, e);
        UpdateMonitor();
    }

    protected virtual void UpdateMonitor()
    {
        var monitor = DirectNFunctions.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL);
        if (monitor.Value == MonitorHandle.Value)
            return;

        MonitorHandle = monitor;
        OnMonitorChanged(this, EventArgs.Empty);
    }

    protected unsafe internal virtual void SetCorner(DWM_WINDOW_CORNER_PREFERENCE corner)
    {
        // works only on Windows 11, does nothing on Windows 10, so we don't check error.
        DirectNFunctions.DwmSetWindowAttribute(Handle, (uint)DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, (nint)(&corner), 4);
    }

    // a dark Windows caption, for a window that has the Windows frame and a dark page. Windows 10 before 20H1 ignores it.
    public unsafe void SetDarkCaption(bool dark)
    {
        BOOL value = dark;
        DirectNFunctions.DwmSetWindowAttribute(Handle, (uint)DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, (nint)(&value), (uint)sizeof(BOOL));
    }

    // apply a Windows 11 system backdrop material (Mica / Acrylic / Tabbed) behind the window.
    // it shows through wherever the window is transparent (a composition-hosted, transparent WebView),
    // it makes no visible difference behind an opaque HWND-hosted WebView. no-op / ignored on Windows 10.
    public unsafe void SetSystemBackdrop(DWM_SYSTEMBACKDROP_TYPE type)
    {
        var value = (int)type;
        DirectNFunctions.DwmSetWindowAttribute(Handle, (uint)DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, (nint)(&value), 4);
    }

    protected virtual void ClearBrowsingDataAll()
    {
        using var profile = _webView?.Profile;
        if (profile == null)
            return;

        _ = profile.ClearBrowsingDataAllAsync();
    }

    private void OnMouseMove(MouseEventArgs e)
    {
        OnMouseMove(this, e);
        if (e.Handled)
            return;

        var keys = AOTrinoExtensions.GetKeys(e.Keys, null);
        ForwardMouseInput(COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE, keys, 0, e.Point);
    }

    private void OnMouseLeave(MouseEventArgs e)
    {
        OnMouseLeave(this, e);
        if (e.Handled)
            return;

        ForwardMouseInput(
            COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE,
            COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS.COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE,
            0,
            POINT.Zero);
    }

    private static uint XButtonData(MouseButton button) => button == MouseButton.X1 ? 1u : button == MouseButton.X2 ? 2u : 0u;

    private void OnMouseButtonDown(MouseButtonEventArgs e)
    {
        OnMouseButtonDown(this, e);
        if (e.Handled)
            return;

        var keys = AOTrinoExtensions.GetKeys(e.Keys, e.Button);
        var kind = e.Button.GetKind(AOTrinoExtensions.ButtonAction.Down);
        ForwardMouseInput(kind, keys, XButtonData(e.Button), e.Point);
    }

    private void OnMouseButtonUp(MouseButtonEventArgs e)
    {
        OnMouseButtonUp(this, e);
        if (e.Handled)
            return;

        var keys = AOTrinoExtensions.GetKeys(e.Keys, e.Button);
        var kind = e.Button.GetKind(AOTrinoExtensions.ButtonAction.Up);
        ForwardMouseInput(kind, keys, XButtonData(e.Button), e.Point);
    }

    private void OnMouseButtonDoubleClick(MouseButtonEventArgs e)
    {
        OnMouseButtonDoubleClick(this, e);
        if (e.Handled)
            return;

        var keys = AOTrinoExtensions.GetKeys(e.Keys, e.Button);
        var kind = e.Button.GetKind(AOTrinoExtensions.ButtonAction.DoubleClick);
        ForwardMouseInput(kind, keys, XButtonData(e.Button), e.Point);
    }

    private void OnMouseWheel(MouseWheelEventArgs e)
    {
        OnMouseWheel(this, e);
        if (e.Handled)
            return;

        var keys = AOTrinoExtensions.GetKeys(e.Keys, null);
        var kind = e.Orientation == Orientation.Horizontal
            ? COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_HORIZONTAL_WHEEL
            : COREWEBVIEW2_MOUSE_EVENT_KIND.COREWEBVIEW2_MOUSE_EVENT_KIND_WHEEL;
        ForwardMouseInput(kind, keys, (uint)(e.Delta * DirectNConstants.WHEEL_DELTA), e.Point);
    }

    protected override LRESULT? WindowProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        MouseButton button;
        switch (msg)
        {
            //https://learn.microsoft.com/en-us/windows/win32/dwm/customframe#appendix-c-hittestnca-function
            case MessageDecoder.WM_ACTIVATE:

                MARGINS margins;
                margins.cxLeftWidth = -1;
                margins.cxRightWidth = -1;
                margins.cyBottomHeight = -1;
                margins.cyTopHeight = -1;
                DirectNFunctions.DwmExtendFrameIntoClientArea(Handle, margins);
                break;

            case MessageDecoder.WM_NCCALCSIZE:
                if (HasSystemFrame)
                    return DirectNFunctions.DefWindowProcW(hwnd, msg, wParam, lParam);

                if (wParam.Value.ToUInt32() != 0)
                {
                    // a full screen window that was maximized before is still zoomed, and must not be cut down to the working area.
                    if (IsZoomed && !_fullScreen)
                    {
                        var monitor = GetMonitor();
                        if (monitor != null)
                        {
                            unsafe
                            {
                                // this is a NCCALCSIZE_PARAMS but we only need the first RECT.
                                *(RECT*)lParam.Value = monitor.WorkingArea;
                            }
                        }
                    }
                    return 0;
                }
                break;

            case MessageDecoder.WM_CREATE:
                var rc = WindowRect;
                SetWindowPos(HWND.Null, rc.left, rc.top, rc.Width, rc.Height, SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
                break;

            case MessageDecoder.WM_NCHITTEST:
                if (HasSystemFrame)
                    return DirectNFunctions.DefWindowProcW(hwnd, msg, wParam, lParam);

                // a full screen window has no edge to resize it by.
                if (_fullScreen)
                    return new LRESULT((nint)HT.HTCLIENT);

                var htn = HitTestWithoutWindowsFrame();
                if (htn.HasValue)
                    return new LRESULT((nint)htn.Value);

                HT? HitTestWithoutWindowsFrame()
                {
                    var rc = WindowRect;
                    var ncx = lParam.Value.SignedLOWORD();
                    var ncy = lParam.Value.SignedHIWORD();
                    var clix = ncx - rc.left;
                    var cliy = ncy - rc.top;
                    if (clix >= 0 && clix < rc.Width && cliy >= 0 && cliy <= rc.Height)
                    {
                        if (clix < AOTrinoExtensions.BorderWidth)
                        {
                            if (cliy <= AOTrinoExtensions.BorderHeight)
                                return HT.HTTOPLEFT;

                            if (cliy >= rc.Height - AOTrinoExtensions.BorderHeight)
                                return HT.HTBOTTOMLEFT;

                            return HT.HTLEFT;
                        }

                        if (clix > rc.Width - AOTrinoExtensions.BorderWidth)
                        {
                            if (cliy <= AOTrinoExtensions.BorderHeight)
                                return HT.HTTOPRIGHT;

                            if (cliy >= rc.Height - AOTrinoExtensions.BorderHeight)
                                return HT.HTBOTTOMRIGHT;

                            return HT.HTRIGHT;
                        }

                        if (cliy < AOTrinoExtensions.BorderHeight)
                            return HT.HTTOP;

                        if (cliy > rc.Height - AOTrinoExtensions.BorderHeight)
                            return HT.HTBOTTOM;

                        var caption = GetCaptionRect();
                        if (caption != null && caption.Value.Contains(clix, cliy))
                            return HT.HTCAPTION;
                    }
                    return null;
                }
                break;

            case MessageDecoder.WM_MOUSEMOVE:
                if (!_mouseTracking)
                {
                    unsafe
                    {
                        // https://learn.microsoft.com/en-us/windows/win32/learnwin32/other-mouse-operations#mouse-tracking-events-hover-and-leave
                        var tme = new TRACKMOUSEEVENT
                        {
                            cbSize = (uint)sizeof(TRACKMOUSEEVENT),
                            dwFlags = TRACKMOUSEEVENT_FLAGS.TME_LEAVE | TRACKMOUSEEVENT_FLAGS.TME_HOVER,
                            hwndTrack = hwnd,
                        };
                        _mouseTracking = DirectNFunctions.TrackMouseEvent(ref tme);
                    }
                }

                OnMouseMove(new MouseEventArgs(lParam.ToPOINT(), (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD()));
                break;

            case MessageDecoder.WM_MOUSELEAVE:
                _mouseTracking = false;
                OnMouseLeave(new MouseEventArgs(POINT.Zero, 0));
                return 0;

            case MessageDecoder.WM_MOUSEHOVER:
                OnMouseHover(this, new MouseEventArgs(lParam.ToPOINT(), (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD()));
                return 0;

            case MessageDecoder.WM_LBUTTONDOWN:
            case MessageDecoder.WM_RBUTTONDOWN:
            case MessageDecoder.WM_MBUTTONDOWN:
            case MessageDecoder.WM_XBUTTONDOWN:
                button = AOTrinoExtensions.MessageToButton(msg, wParam);
                _capturedButtons[(int)button] = true;
                DirectNFunctions.SetCapture(hwnd);
                OnMouseButtonDown(new MouseButtonEventArgs(lParam.ToPOINT(), (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD(), button));
                break;

            case MessageDecoder.WM_LBUTTONUP:
            case MessageDecoder.WM_RBUTTONUP:
            case MessageDecoder.WM_MBUTTONUP:
            case MessageDecoder.WM_XBUTTONUP:
                button = AOTrinoExtensions.MessageToButton(msg, wParam);
                _capturedButtons[(int)button] = false;
                DirectNFunctions.ReleaseCapture();
                OnMouseButtonUp(new MouseButtonEventArgs(lParam.ToPOINT(), (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD(), button));
                break;

            case MessageDecoder.WM_LBUTTONDBLCLK:
            case MessageDecoder.WM_RBUTTONDBLCLK:
            case MessageDecoder.WM_MBUTTONDBLCLK:
            case MessageDecoder.WM_XBUTTONDBLCLK:
                if (!SendDoubleClicks)
                    break;

                button = AOTrinoExtensions.MessageToButton(msg, wParam);
                var e3 = new MouseButtonEventArgs(lParam.ToPOINT(), (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD(), button);
                OnMouseButtonDoubleClick(e3);
                break;

            case MessageDecoder.WM_NCLBUTTONDBLCLK:
            case MessageDecoder.WM_NCRBUTTONDBLCLK:
            case MessageDecoder.WM_NCMBUTTONDBLCLK:
            case MessageDecoder.WM_NCXBUTTONDBLCLK:
                var pt4 = ScreenToClient(lParam.ToPOINT());
                if (msg == MessageDecoder.WM_NCLBUTTONDBLCLK)
                {
                    var caption = GetCaptionRect();
                    if (caption != null && caption.Value.Contains(pt4))
                    {
                        Show(IsZoomed ? SHOW_WINDOW_CMD.SW_RESTORE : SHOW_WINDOW_CMD.SW_SHOWMAXIMIZED);
                        return 0;
                    }
                }

                if (!SendDoubleClicks)
                    break;

                button = AOTrinoExtensions.MessageToButton(msg, wParam);
                var flags = button.ToFlags();
                if (VIRTUAL_KEY.VK_SHIFT.IsPressed())
                {
                    flags |= MODIFIERKEYS_FLAGS.MK_SHIFT;
                }

                if (VIRTUAL_KEY.VK_CONTROL.IsPressed())
                {
                    flags |= MODIFIERKEYS_FLAGS.MK_CONTROL;
                }

                var e4 = new MouseButtonEventArgs(pt4, flags, button);
                OnMouseButtonDoubleClick(e4);
                break;

            case MessageDecoder.WM_MOUSEHWHEEL:
            case MessageDecoder.WM_MOUSEWHEEL:
                OnMouseWheel(new MouseWheelEventArgs(
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    (MODIFIERKEYS_FLAGS)wParam.Value.LOWORD(),
                    wParam.Value.SignedHIWORD(),
                    msg == MessageDecoder.WM_MOUSEHWHEEL ? Orientation.Horizontal : Orientation.Vertical));
                break;

            case MessageDecoder.WM_POINTERHWHEEL:
            case MessageDecoder.WM_POINTERWHEEL:
                var pwe = new PointerWheelEventArgs(
                    wParam.GetPointerId(),
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    wParam.Value.SignedHIWORD(),
                    msg == MessageDecoder.WM_POINTERHWHEEL ? Orientation.Horizontal : Orientation.Vertical);
                OnPointerWheel(this, pwe);
                if (!pwe.Handled)
                {
                    // send as mouse event.
                    var winfo = pwe.PointerInfo;
                    var mwe = new MouseWheelEventArgs(pwe.Point, (MODIFIERKEYS_FLAGS)winfo.dwKeyStates, pwe.Delta, pwe.Orientation) { SourcePointerEvent = pwe };
                    OnMouseWheel(mwe);
                }
                break;

            case MessageDecoder.WM_POINTERACTIVATE:
                if (TryForwardPointerInput(msg, wParam, lParam))
                    return 0;

                var pa = new PointerActivateEventArgs(
                    wParam.GetPointerId(),
                    new(lParam),
                    wParam.GetPointerHitTest());
                OnPointerActivate(this, pa);
                if (pa.Result != null)
                    return new((int)pa.Result.Value);

                break;

            case MessageDecoder.WM_POINTERENTER:
                if (TryForwardPointerInput(msg, wParam, lParam))
                    return 0;

                OnPointerEnter(this, new PointerEnterEventArgs(
                    wParam.GetPointerId(),
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    wParam.GetPointerFlags()));
                break;

            case MessageDecoder.WM_POINTERLEAVE:
                if (TryForwardPointerInput(msg, wParam, lParam))
                    return 0;

                OnPointerLeave(this, new PointerLeaveEventArgs(
                    wParam.GetPointerId(),
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    wParam.GetPointerFlags()));
                break;

            case MessageDecoder.WM_POINTERUPDATE:
                if (TryForwardPointerInput(msg, wParam, lParam))
                    return 0;

                var ppe = new PointerUpdateEventArgs(
                    wParam.GetPointerId(),
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    wParam.GetPointerFlags()
                    );
                OnPointerUpdate(this, ppe);
                if (!ppe.Handled)
                {
                    // send as mouse event.
                    if (ppe.IsInContact)
                    {
                        OnMouseMove(new MouseEventArgs(ppe.Point, 0) { SourcePointerEvent = ppe });
                    }
                    else
                    {
                        OnMouseHover(this, new MouseEventArgs(ppe.Point, 0) { SourcePointerEvent = ppe });
                    }
                }
                break;

            case MessageDecoder.WM_POINTERDOWN:
            case MessageDecoder.WM_POINTERUP:
                if (TryForwardPointerInput(msg, wParam, lParam))
                    return 0;

                var pce = new PointerContactChangedEventArgs(
                    wParam.GetPointerId(),
                    lParam.ToPOINT().ScreenToClient(hwnd),
                    wParam.GetPointerFlags(),
                    msg == MessageDecoder.WM_POINTERUP);
                var info = pce.PointerInfo;
                var isUp = msg == MessageDecoder.WM_POINTERUP;

                // determine double click.
                if (!isUp)
                {
                    var cx = DirectNFunctions.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK);
                    var cy = DirectNFunctions.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYDOUBLECLK);

                    var pt = pce.Point;
                    pce.IsDoubleClick = _lastPointerDownTime + DirectNFunctions.GetDoubleClickTime() * 10000 > info.PerformanceCount
                        && Math.Abs(_lastPointerDownPositionX - pt.x) < cx
                        && Math.Abs(_lastPointerDownPositionY - pt.y) < cy;

                    if (!pce.IsDoubleClick)
                    {
                        _lastPointerDownPositionX = pt.x;
                        _lastPointerDownPositionY = pt.y;
                        _lastPointerDownTime = info.PerformanceCount;
                    }
                }

                OnPointerContactChanged(this, pce);
                if (!pce.Handled)
                {
                    // send as mouse event.
                    var mb = pce.MouseButton;
                    if (!mb.HasValue)
                    {
                        // huh? which button then?.
                        Application.TraceWarning("msg: " + MessageDecoder.MsgToString(msg) + " unhandled");
                        break;
                    }

                    var me = new MouseButtonEventArgs(pce.Point, (MODIFIERKEYS_FLAGS)info.dwKeyStates, mb.Value) { SourcePointerEvent = pce };
                    if (pce.IsDoubleClick)
                    {
                        OnMouseButtonDoubleClick(me);
                    }
                    else
                    {
                        if (isUp)
                        {
                            OnMouseButtonUp(me);
                        }
                        else
                        {
                            OnMouseButtonDown(me);
                        }
                    }
                }
                break;

            case MessageDecoder.WM_CHAR:
            case MessageDecoder.WM_SYSCHAR:
                var e = new KeyPressEventArgs(wParam.Value.ToUInt32());
                OnKeyPress(this, e);
                if (e.Handled)
                    return null;

                break;

            case MessageDecoder.WM_KEYDOWN:
            case MessageDecoder.WM_KEYUP:
            case MessageDecoder.WM_SYSKEYDOWN:
            case MessageDecoder.WM_SYSKEYUP:
                var vk = (VIRTUAL_KEY)wParam.Value.ToUInt32();
                var e2 = new KeyEventArgs(vk, (uint)lParam.Value.ToInt64(), ((char)DirectNFunctions.MapVirtualKeyW((uint)vk, MAP_VIRTUAL_KEY_TYPE.MAPVK_VK_TO_CHAR)).ToString());
                if (e2.IsUp)
                {
                    OnKeyUp(this, e2);
                }
                else
                {
                    OnKeyDown(this, e2);
                }
                if (e2.Handled)
                    return null;

                break;
        }
        return base.WindowProc(hwnd, msg, wParam, lParam);
    }

    protected override bool OnMoving(ref RECT rc)
    {
        _baseController?.NotifyParentWindowPositionChanged().ThrowOnError();
        return base.OnMoving(ref rc);
    }

    protected override bool OnMoved()
    {
        _baseController?.NotifyParentWindowPositionChanged().ThrowOnError();
        return base.OnMoved();
    }

    protected override bool OnResized(WindowResizedType type, SIZE size)
    {
        _baseController?.Bounds = ClientRect;
        return base.OnResized(type, size);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Exchange(ref _webViewEvents, null)?.Dispose();

            if (_dropTarget != null)
            {
                DirectNFunctions.RevokeDragDrop(Handle);
                _dropTarget = null;
            }

            _environment?.Dispose();
        }
        base.Dispose(disposing);
    }
}
