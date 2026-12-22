using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using DeskPilot.Core;
using DeskPilot.Providers;
using DeskPilot.Windows;

namespace DeskPilot.App;

public partial class OverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private readonly CancellationTokenSource _cts = new();
    private readonly KillSwitchHook _killSwitch = new();
    private readonly OllamaProvider _provider = new();
    private readonly Win32InputExecutor _executor = new();
    private readonly GdiScreenCapturer _screen = new();
    private readonly DesktopAgent _agent;
    private readonly WhisperVoiceListener _voice = new();
    private readonly PushToTalkWindow _pushToTalk;

    private int _isProcessing;
    private CancellationTokenSource? _requestCts;
    private bool _isListening;
    private int _audioLevel;
    private string _banner = "DeskPilot ready";
    private string _currentRequest = string.Empty;

    public OverlayWindow()
    {
        InitializeComponent();
        _agent = new DesktopAgent(_provider, _executor, _screen, maxSteps: 12);
        _pushToTalk = new PushToTalkWindow(_voice);
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        // Keep the status pill out of the screenshots sent to the vision model.
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _killSwitch.Triggered += OnKillSwitch;
        _killSwitch.Start();

        _voice.TranscriptReady += OnTranscriptReady;
        _voice.AudioLevelChanged += OnAudioLevel;
        _voice.StatusChanged += OnVoiceStatus;
        _voice.Failed += OnVoiceFailed;

        StatusText.Text = "Preparing local speech recognition...";
        try
        {
            await _voice.StartAsync(_cts.Token);
            _isListening = true;
            _banner = "Ready — hold the mic button or just speak";
            // The overlay is shown by now, so it is a valid Owner. Owning the
            // button keeps it above the overlay and closes it with the app.
            _pushToTalk.Owner = this;
            _pushToTalk.Show();
            ShowListening();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Stopped by Esc×2 kill switch";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Voice recognition unavailable: {ex.Message}";
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _cts.Cancel();
        _requestCts?.Cancel();
        _voice.TranscriptReady -= OnTranscriptReady;
        _voice.AudioLevelChanged -= OnAudioLevel;
        _voice.StatusChanged -= OnVoiceStatus;
        _voice.Failed -= OnVoiceFailed;
        _pushToTalk.Close();
        _voice.Dispose();
        _killSwitch.Dispose();
        _cts.Dispose();
    }

    private void OnKillSwitch()
    {
        Dispatcher.Invoke(() =>
        {
            _cts.Cancel();
            _requestCts?.Cancel();
            _isListening = false;
            _voice.Pause();
            _pushToTalk.Hide();
            StatusText.Text = "Stopped by Esc×2 kill switch";
        });
    }

    private void OnVoiceStatus(string status)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_cts.IsCancellationRequested)
                return;

            if (Volatile.Read(ref _isProcessing) != 0)
                return;

            if (_isListening)
                StatusText.Text = $"{status}\n{ListeningLine()}";
            else
                StatusText.Text = status;
        }));
    }

    private void OnVoiceFailed(Exception ex)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_cts.IsCancellationRequested)
                return;

            _banner = $"Voice error: {ex.Message}";
            if (Volatile.Read(ref _isProcessing) == 0)
                StatusText.Text = _banner;
        }));
    }

    private void OnAudioLevel(int level)
    {
        _audioLevel = level;
        if (!_isListening || _cts.IsCancellationRequested)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isListening || Volatile.Read(ref _isProcessing) != 0 || _cts.IsCancellationRequested)
                return;

            StatusText.Text = $"{_banner}\n{ListeningLine()}";
        }));
    }

    private void OnTranscriptReady(string text)
    {
        Dispatcher.BeginInvoke(new Action(() => _ = HandleVoiceRequestAsync(text)));
    }

    private string ListeningLine() =>
        $"Listening • {_provider.Name} • speech: {_voice.ModelName} • mic {_audioLevel}% • hold the mic button or say \"stop\" • Esc twice stops";

    private void ShowListening()
    {
        if (!_isListening || Volatile.Read(ref _isProcessing) != 0 || _cts.IsCancellationRequested)
            return;

        StatusText.Text = $"{_banner}\n{ListeningLine()}";
    }

    private async Task HandleVoiceRequestAsync(string request)
    {
        if (_cts.IsCancellationRequested)
            return;

        // A spoken stop word cancels the request in progress. The microphone keeps
        // listening during agent runs so the user can interrupt by voice.
        if (VoiceText.IsStop(request))
        {
            var active = _requestCts;
            if (Volatile.Read(ref _isProcessing) != 0 && active is not null)
            {
                try
                {
                    active.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The request finished on its own just before the cancel.
                }
                StatusText.Text = $"Heard: \"{request}\"\nStopping...";
            }
            else
            {
                StatusText.Text = $"{_banner}\nStopped. {ListeningLine()}";
            }
            return;
        }

        if (Interlocked.Exchange(ref _isProcessing, 1) != 0)
        {
            // Already running another request; ignore chatter while it works.
            return;
        }

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _requestCts = requestCts;
        _currentRequest = request;
        try
        {
            StatusText.Text = $"Heard: \"{request}\"\nThinking...";

            var result = await _agent.RunAsync(
                request,
                status => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_cts.IsCancellationRequested && !requestCts.IsCancellationRequested)
                        StatusText.Text = $"{status}\nHeard: \"{request}\"";
                })),
                requestCts.Token);

            _banner = result.Success
                ? $"Done: {result.Message}"
                : $"Stopped: {result.Message}";
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            _banner = "Stopped by Esc×2 kill switch";
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
        {
            _banner = "Stopped.";
        }
        catch (HttpRequestException ex)
        {
            _banner = $"Ollama connection failed: {ex.Message}";
        }
        catch (JsonException ex)
        {
            _banner = $"Invalid Ollama response: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            _banner = $"Could not perform request: {ex.Message}";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _banner = $"Could not launch application: {ex.Message}";
        }
        catch (Exception ex)
        {
            _banner = $"Error: {ex.Message}";
        }
        finally
        {
            _requestCts = null;
            Interlocked.Exchange(ref _isProcessing, 0);

            if (!_cts.IsCancellationRequested)
            {
                StatusText.Text = $"{_banner}\nHeard: \"{_currentRequest}\"\n{ListeningLine()}";
            }
            else
            {
                StatusText.Text = _banner;
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
