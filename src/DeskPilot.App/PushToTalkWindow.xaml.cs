using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskPilot.App;

/// <summary>
/// Small always-on-top "hold to talk" button. It deliberately does not activate
/// or take keyboard focus, so holding it does not switch away from the app the
/// agent is working in.
/// </summary>
public partial class PushToTalkWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private static readonly Brush IdleBadge = new SolidColorBrush(Color.FromRgb(0x2F, 0x7C, 0xF6));
    private static readonly Brush RecordingBadge = new SolidColorBrush(Color.FromRgb(0xD9, 0x3A, 0x3A));
    private static readonly Brush IdleShell = new SolidColorBrush(Color.FromArgb(0xE6, 0x1B, 0x1B, 0x1F));
    private static readonly Brush HoverShell = new SolidColorBrush(Color.FromArgb(0xF2, 0x2A, 0x2A, 0x30));

    private const int VK_LBUTTON = 0x01;

    private readonly WhisperVoiceListener _voice;
    private readonly DispatcherTimer _releaseWatch;
    private bool _holding;

    public PushToTalkWindow(WhisperVoiceListener voice)
    {
        _voice = voice;
        InitializeComponent();
        _releaseWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _releaseWatch.Tick += OnReleaseWatchTick;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        // Keep the button out of screenshots sent to the vision model.
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - ActualWidth) / 2;
        Top = work.Bottom - ActualHeight - 18;
        _voice.AudioLevelChanged += OnAudioLevel;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _releaseWatch.Stop();
        _voice.AudioLevelChanged -= OnAudioLevel;
    }

    private void OnReleaseWatchTick(object? sender, EventArgs e)
    {
        // Mouse capture can be lost on a no-activate window; poll the physical
        // button so a release outside the button always ends the recording.
        if (_holding && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
            FinishPushToTalk();
    }

    private void OnTalkEnter(object sender, MouseEventArgs e)
    {
        if (!_holding)
            TalkButton.Background = HoverShell;
    }

    private void OnTalkLeave(object sender, MouseEventArgs e)
    {
        if (!_holding)
            TalkButton.Background = IdleShell;
    }

    private void OnTalkDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _holding)
            return;

        if (!_voice.BeginPushToTalk())
        {
            TitleText.Text = "Not ready yet";
            HintText.Text = "Wait for the model to finish, then hold again";
            e.Handled = true;
            return;
        }

        _holding = true;
        TalkButton.Background = HoverShell;
        TalkButton.CaptureMouse();
        _releaseWatch.Start();
        SetRecording(true);
        e.Handled = true;
    }

    private void OnTalkUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        FinishPushToTalk();
        e.Handled = true;
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        FinishPushToTalk();
    }

    private void FinishPushToTalk()
    {
        if (!_holding)
            return;

        _holding = false;
        _releaseWatch.Stop();
        SetRecording(false);

        if (TalkButton.IsMouseCaptured)
            TalkButton.ReleaseMouseCapture();

        _voice.EndPushToTalk();
    }

    private void SetRecording(bool recording)
    {
        MicBadge.Background = recording ? RecordingBadge : IdleBadge;
        TitleText.Text = recording ? "Listening..." : "Hold to talk";
        HintText.Text = recording ? "Release to send" : "Press and hold • Esc×2 stops";
    }

    private void OnAudioLevel(int level)
    {
        if (!_holding)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_holding)
                HintText.Text = $"Mic {level}% • release to send";
        }));
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
