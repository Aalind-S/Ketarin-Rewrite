using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Net;
using System.Net.Http;

namespace Ketarin.Desktop;

internal static class BrowserPageService
{
    private static readonly SemaphoreSlim VerificationGate = new(1);
    private static CoreWebView2Environment? environment;
    // Only startup and final cookie handoff are serialized. Navigations, downloads and
    // verification run outside the gate, on independent controllers in the same profile.
    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);
    private static readonly HashSet<WebView2> views = [];
    private static CoreWebView2Cookie[] sessionCookies = [];
    private static Task previousExit = Task.CompletedTask;

    private static async Task ObserveExitAsync(CoreWebView2Environment current)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, CoreWebView2BrowserProcessExitedEventArgs args) => exited.TrySetResult();
        try
        {
            current.BrowserProcessExited += OnExit;
            // Another application instance may still be using this data folder.
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        finally
        {
            try { current.BrowserProcessExited -= OnExit; }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
    }

    internal static void CloseSession()
    {
        Application.Current?.Dispatcher.VerifyAccess();
        foreach (var view in views.ToArray()) DisposeView(view);
        views.Clear();
        environment = null;
        sessionCookies = [];
    }

    internal static Task InitializePreviewAsync(Window window, WebView2 view)
    {
        // WPF tears down the child HWND before Closed. Finish the last cookie
        // handoff first, including when the preview was closed during startup.
        Task? release = null;
        window.Closing += async (_, e) =>
        {
            if (release?.IsCompleted == true) return;
            e.Cancel = true;
            if (release is not null) return;
            release = ReleaseAsync(view);
            await release;
            _ = window.Dispatcher.InvokeAsync(() => { if (window.IsVisible) window.Close(); });
        };
        // Owner shutdown can skip Closing for an owned window.
        window.Closed += async (_, _) => await (release ??= ReleaseAsync(view));
        return InitializeAsync(view);
    }

    private static void DisposeView(WebView2 view)
    {
        try { view.Dispose(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    private static async Task ReleaseAsync(WebView2 view)
    {
        view.Dispatcher.VerifyAccess();
        if (!views.Contains(view))
        {
            DisposeView(view); // Cancelled before acquiring the startup gate.
            return;
        }
        await LifecycleGate.WaitAsync();
        try
        {
            if (views.Count == 1 && view.CoreWebView2 is { } core)
            {
                // Keep only session cookies in memory. Persistent cookies stay in the
                // WebView2 profile. Never pin a hidden controller between requests.
                var cookies = await core.CookieManager.GetCookiesAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
                sessionCookies = cookies.Where(cookie => cookie.IsSession).ToArray();
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException or OperationCanceledException)
        {
            // A failed browser must not prevent disposal or mask the original result.
        }
        finally
        {
            views.Remove(view);
            if (views.Count == 0 && environment is { } current)
            {
                // A rapid restart must not attach to a browser already shutting down.
                previousExit = ObserveExitAsync(current);
                environment = null;
            }
            try { DisposeView(view); }
            finally { LifecycleGate.Release(); }
        }
    }

    private static async Task InitializeAsync(WebView2 view, bool allowDownloads = false, CancellationToken token = default)
    {
        view.Dispatcher.VerifyAccess();
        await LifecycleGate.WaitAsync(token);
        try
        {
            views.Add(view);
            await previousExit.WaitAsync(token);
            environment ??= await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(AppContext.BaseDirectory, "WebView2")).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await view.EnsureCoreWebView2Async(environment).WaitAsync(token);
            var manager = view.CoreWebView2.CookieManager;
            foreach (var cookie in sessionCookies)
            {
                try { manager.AddOrUpdateCookie(cookie); }
                catch (ArgumentException) { } // Skip cookies rejected by the runtime.
            }
            sessionCookies = [];
        }
        finally { LifecycleGate.Release(); }
        var core = view.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        // A package/variable retrieval browser has no need for device permissions or
        // launching installed applications through external URL schemes.
        core.PermissionRequested += (_, e) =>
        {
            e.SavesInProfile = false;
            e.State = CoreWebView2PermissionState.Deny;
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        if (!allowDownloads) core.DownloadStarting += (_, e) => e.Cancel = true;
        core.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) || target.Scheme is not ("https" or "http"))
                e.Cancel = true;
        };
    }

    internal static Task<(string? EntityTag, DateTimeOffset? Modified)> DownloadAsync(Uri uri, string destination, CancellationToken token, Action<TransferStatus>? statusProgress, Action reserve) =>
        Application.Current.Dispatcher.InvokeAsync(() => DownloadVisibleAsync(uri, destination, token, statusProgress, reserve)).Task.Unwrap();

    private static async Task<(string? EntityTag, DateTimeOffset? Modified)> DownloadVisibleAsync(Uri uri, string destination, CancellationToken token, Action<TransferStatus>? statusProgress, Action reserve)
    {
        var view = new WebView2();
        var window = new Window { Title = "Browser download", Width = 900, Height = 620, Content = view, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2DownloadOperation? operation = null;
        var headers = new Dictionary<string, (string? Tag, DateTimeOffset? Date)>(StringComparer.Ordinal);
        var closed = false;
        var finishing = false;
        // WebView2 can request that the attachment's initial blank window close
        // before the download completes. Let the transfer own this hidden host.
        window.Closing += (_, e) => { if (operation is not null && !finishing) e.Cancel = true; };
        window.Closed += (_, _) => { closed = true; done.TrySetCanceled(); };
        try
        {
            token.ThrowIfCancellationRequested();
            window.Show();
            await InitializeAsync(view, allowDownloads: true, token: token);
            token.ThrowIfCancellationRequested();
            view.CoreWebView2.WebResourceResponseReceived += (_, e) =>
            {
                if (e.Response.StatusCode != 200) return;
                var h = e.Response.Headers;
                var tag = h.Contains("ETag") ? h.GetHeader("ETag") : null;
                DateTimeOffset? date = h.Contains("Last-Modified") && DateTimeOffset.TryParse(h.GetHeader("Last-Modified"), out var modified) ? modified : null;
                headers[e.Request.Uri] = (tag, date);
            };
            var expectedDownload = uri.AbsoluteUri;
            view.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (e.IsRedirected) expectedDownload = e.Uri;
            };
            view.CoreWebView2.DownloadStarting += (_, e) =>
            {
                using var deferral = e.GetDeferral();
                if (token.IsCancellationRequested || operation is not null || !string.Equals(e.DownloadOperation.Uri, expectedDownload, StringComparison.Ordinal))
                { e.Cancel = true; return; }
                try { reserve(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    e.Cancel = true;
                    done.TrySetException(error);
                    return;
                }
                e.ResultFilePath = destination;
                e.Handled = true;
                operation = e.DownloadOperation;
                void ReportBytes(bool restarted = false) => statusProgress?.Invoke(new(TransferPhase.Downloading, operation.BytesReceived,
                    operation.TotalBytesToReceive is > 0 and <= long.MaxValue ? (long?)operation.TotalBytesToReceive : null) { Restarted = restarted });
                operation.BytesReceivedChanged += (_, _) => ReportBytes();
                ReportBytes(restarted: true);
                void ReportState()
                {
                    if (operation.State == CoreWebView2DownloadState.Completed) done.TrySetResult(true);
                    if (operation.State == CoreWebView2DownloadState.Interrupted)
                        done.TrySetException(new IOException($"Browser download interrupted ({operation.InterruptReason})."));
                }
                operation.StateChanged += (_, _) => ReportState();
                ReportState();
            };
            view.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                if (operation is null && e.HttpStatusCode >= 400)
                    done.TrySetException(new IOException($"Browser download failed (HTTP {e.HttpStatusCode}): {DownloadRequest.SafeDisplayUrl(uri)}. Verify access in browser preview and retry."));
            };
            view.CoreWebView2.Navigate(uri.AbsoluteUri);
            await done.Task.WaitAsync(token);
            return operation is not null && headers.TryGetValue(operation.Uri, out var metadata) ? metadata : (null, null);
        }
        finally
        {
            // Cancellation can race with the runtime disposing its native download object.
            // Cleanup must not replace the real transfer error or cancellation result.
            try
            {
                if (!closed && operation?.State == CoreWebView2DownloadState.InProgress) operation.Cancel();
            }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            finally
            {
                try { await ReleaseAsync(view); }
                finally { finishing = true; if (!closed) window.Close(); }
            }
        }
    }

    private sealed class MetadataContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    internal static async Task<HttpResponseMessage> ProbeAsync(Uri uri, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try { return await Application.Current.Dispatcher.InvokeAsync(() => ProbeOnUiAsync(uri, deadline.Token)).Task.Unwrap(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException($"Browser metadata timed out: {DownloadRequest.SafeDisplayUrl(uri)}"); }
    }

    private static async Task<HttpResponseMessage> ProbeOnUiAsync(Uri uri, CancellationToken token)
    {
        var view = new WebView2();
        var window = new Window { Content = view, Width = 800, Height = 600, ShowInTaskbar = false,
            ShowActivated = false, Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            token.ThrowIfCancellationRequested();
            window.Show();
            await InitializeAsync(view, token: token);
            token.ThrowIfCancellationRequested();
            var core = view.CoreWebView2;
            var expected = uri.AbsoluteUri;
            var completion = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationStarting += (_, e) => expected = e.Uri;
            core.WebResourceResponseReceived += (_, e) =>
            {
                if (completion.Task.IsCompleted || !string.Equals(e.Request.Uri, expected, StringComparison.Ordinal)) return;
                var status = e.Response.StatusCode;
                if (status is >= 300 and < 400) return;
                var response = new HttpResponseMessage((HttpStatusCode)status)
                { Content = new MetadataContent(), RequestMessage = new HttpRequestMessage(HttpMethod.Get, e.Request.Uri) };
                foreach (var header in e.Response.Headers)
                {
                    if (!response.Headers.TryAddWithoutValidation(header.Key, header.Value))
                        response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                if (!e.Response.Headers.Contains("Content-Length")) response.Content.Headers.ContentLength = null;
                if (!completion.TrySetResult(response)) response.Dispose();
            };
            core.NavigateWithWebResourceRequest(environment!.CreateWebResourceRequest(uri.AbsoluteUri, "GET", null, "Range: bytes=0-0\r\n"));
            return await completion.Task.WaitAsync(token);
        }
        finally
        {
            try { await ReleaseAsync(view); }
            finally { window.Close(); }
        }
    }

    internal static async Task<string> ReadAsync(BrowserVariableRequest request, int delay, TimeSpan maxTime, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(maxTime);
        try
        {
            return await Application.Current.Dispatcher.InvokeAsync(() => RenderAsync(request, delay, timeout.Token)).Task.Unwrap();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Browser page timed out: {DownloadRequest.SafeDisplayUrl(request.Url)}");
        }
    }

    internal static void NavigateVariable(WebView2 view, BrowserVariableRequest request)
    {
        if (!request.Scoped) { view.CoreWebView2.Navigate(request.Url.AbsoluteUri); return; }
        var headers = string.Concat(request.Headers.Select(h => $"{h.Name}: {h.Value}\r\n"));
        var body = request.Body is null ? null : new MemoryStream(request.Body, writable: false);
        view.CoreWebView2.NavigateWithWebResourceRequest(environment!.CreateWebResourceRequest(request.Url.AbsoluteUri, request.Method, body, headers));
    }

    private static bool IsJsonMediaType(string contentType)
    {
        var type = contentType.Split(';', 2)[0].Trim();
        return type.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("text/json", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> ReadJsonResponseAsync(CoreWebView2WebResourceResponseView response, CancellationToken token)
    {
        try
        {
            using var source = await response.GetContentAsync().WaitAsync(token);
            if (source is null) return null;
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(bytes, token)) > 0)
            {
                if (buffer.Length + count > 2 * 1024 * 1024) return null;
                buffer.Write(bytes, 0, count);
            }
            buffer.Position = 0;
            using var reader = new StreamReader(buffer, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync(token);
            using var document = JsonDocument.Parse(json);
            return json;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException or JsonException or OperationCanceledException or InvalidOperationException) { return null; }
    }
    private static async Task<string> RenderAsync(BrowserVariableRequest request, int delay, CancellationToken token)
    {
        var uri = request.Url;
        var view = new WebView2();
        var window = new Window { Content = view, Width = 800, Height = 600, ShowInTaskbar = false,
            ShowActivated = false, Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            token.ThrowIfCancellationRequested();
            window.Show();
            await InitializeAsync(view, token: token);
            token.ThrowIfCancellationRequested();
            var core = view.CoreWebView2;
            var completed = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            CoreWebView2NavigationCompletedEventArgs? latestNavigation = null;
            string? navigationUrl = null;
            Task<string?>? rawJson = null;
            bool jsonResponse = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) || !request.AllowsNavigation(target))
                {
                    e.Cancel = true;
                    completed.TrySetException(new IOException("WebView2 blocked a cross-origin navigation for a custom request. Use the final URL directly."));
                    return;
                }
                latestNavigation = null;
                navigationUrl = target.GetLeftPart(UriPartial.Path) + target.Query;
                rawJson = null;
                jsonResponse = false;
            };
            core.WebResourceResponseReceived += (_, e) =>
            {
                if (e.Response.StatusCode is < 200 or >= 300 || navigationUrl is null ||
                    !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var responseUri) ||
                    responseUri.GetLeftPart(UriPartial.Path) + responseUri.Query != navigationUrl ||
                    e.Request.Headers.Contains("Sec-Fetch-Dest") && e.Request.Headers.GetHeader("Sec-Fetch-Dest") != "document") return;
                var headers = e.Response.Headers;
                if (!headers.Contains("Content-Type") || !IsJsonMediaType(headers.GetHeader("Content-Type"))) return;
                jsonResponse = true;
                rawJson = ReadJsonResponseAsync(e.Response, token);
            };
            core.NavigationCompleted += (_, e) => { latestNavigation = e; completed.TrySetResult(e); };
            NavigateVariable(view, request);
            var result = await completed.Task.WaitAsync(token);
            if (result.HttpStatusCode == 403 && request.Scoped)
                throw new IOException($"Browser {request.Method} returned HTTP 403: {DownloadRequest.SafeDisplayUrl(uri)}. Verify access separately with a normal browser GET, then retry the request manually.");
            if (result.HttpStatusCode == 403)
            {
                // Do not extract from access-denied pages. A visible, user-confirmed
                // session is required before accepting a subsequent successful page.
                core.Stop();
                await VerificationGate.WaitAsync(token);
                try
                {
                    var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    
                    var layout = new DockPanel();
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                    var skip = new Button { Content = "Skip job", Margin = new Thickness(8) };
                    var resume = new Button { Content = "Continue", Margin = new Thickness(8) };
                    var reload = new Button { Content = "Reload", Margin = new Thickness(8) };
                    var status = new TextBlock { Text = "Verify access in the browser, then click Continue.", Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
                    buttons.Children.Add(skip);
                    buttons.Children.Add(reload);
                    buttons.Children.Add(resume);
                    DockPanel.SetDock(buttons, Dock.Bottom);
                    DockPanel.SetDock(status, Dock.Bottom);
                    layout.Children.Add(buttons);
                    layout.Children.Add(status);
                    window.Content = null;
                    layout.Children.Add(view);
                    window.Content = layout;
                    window.Title = "Browser verification � " + uri.Host;
                    window.Left = Math.Max(0, (SystemParameters.WorkArea.Width - window.Width) / 2);
                    window.Top = Math.Max(0, (SystemParameters.WorkArea.Height - window.Height) / 2);
                    window.ShowInTaskbar = true;
                    window.Activate();
                    reload.Click += (_, _) => { latestNavigation = null; core.Navigate(uri.AbsoluteUri); };
                    window.Closed += (_, _) => decision.TrySetResult(false);
                    skip.Click += (_, _) => decision.TrySetResult(false);
                    resume.Click += (_, _) =>
                    {
                        if (latestNavigation is not { IsSuccess: true } latest || latest.HttpStatusCode >= 400)
                        {
                            status.Text = "The page has not loaded successfully. Verify access before continuing.";
                            return;
                        }
                        decision.TrySetResult(true);
                    };
                    if (!await decision.Task.WaitAsync(token))
                        throw new IOException($"Browser verification skipped: {DownloadRequest.SafeDisplayUrl(uri)}");
                    result = latestNavigation!;
                }
                finally { VerificationGate.Release(); }
            }
            if (!result.IsSuccess || result.HttpStatusCode >= 400)
                throw new IOException($"Browser navigation failed (HTTP {result.HttpStatusCode}, {result.WebErrorStatus}): {DownloadRequest.SafeDisplayUrl(uri)}");
            await Task.Delay(TimeSpan.FromSeconds(delay), token);
            // JSON APIs need their original content, not Chromium's HTML JSON viewer.
            if (rawJson is not null && await rawJson.WaitAsync(token) is { } original) return original;
            var media = await core.ExecuteScriptAsync("document.contentType").WaitAsync(token);
            if (jsonResponse || IsJsonMediaType(JsonSerializer.Deserialize<string>(media) ?? ""))
            {
                var body = await core.ExecuteScriptAsync("document.body.innerText").WaitAsync(token);
                var value = JsonSerializer.Deserialize<string>(body) ?? "";
                if (value.Length > 2 * 1024 * 1024) throw new IOException("Browser JSON response exceeds 2 MiB.");
                try { using var document = JsonDocument.Parse(value); }
                catch (JsonException) { throw new IOException("WebView2 did not return valid JSON."); }
                return value;
            }
            var json = await core.ExecuteScriptAsync("document.documentElement.outerHTML").WaitAsync(token);
            return JsonSerializer.Deserialize<string>(json) ?? throw new IOException($"Browser returned no HTML: {DownloadRequest.SafeDisplayUrl(uri)}");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            throw new InvalidOperationException("Microsoft Edge WebView2 Runtime is not installed. Install it or use standard HTTP retrieval.");
        }
        finally
        {
            try { await ReleaseAsync(view); }
            finally { window.Close(); }
        }
    }
}
