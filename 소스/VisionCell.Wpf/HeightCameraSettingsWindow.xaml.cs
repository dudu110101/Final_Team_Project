using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionCell.Cam2Inspection;

namespace VisionCell.Wpf;

public partial class HeightCameraSettingsWindow : Window
{
    private readonly Cam2Session _session;
    private bool _busy;
    private bool _saving;
    private VideoSetting[] _videoSettings = [];
    private string? _videoDeviceId;

    internal HeightCameraSettingsWindow(Cam2Session session)
    {
        _session = session;
        InitializeComponent();
        DataContext = session.Height;
        session.Height.PropertyChanged += HeightChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        _session.Height.PropertyChanged -= HeightChanged;
        base.OnClosed(e);
    }

    private void HeightChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Cam2HeightSession.ActiveDeviceId))
            UpdateDeviceLabels(_session.Height.ActiveDeviceId);
    }

    private async void RefreshDevices(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        Message.Text = "Windows 카메라 목록을 확인하는 중입니다.";
        try
        {
            var reply = await _session.Height.CameraCommandAsync("list", _session.CameraDeviceId);
            if (!reply.Ready) throw new IOException(reply.Message);
            Devices.Items.Clear();
            foreach (var device in reply.Devices ?? [])
                Devices.Items.Add(new ComboBoxItem { IsEnabled = !device.Upper, Tag = device });
            UpdateDeviceLabels(reply.ActiveDeviceId);
            if (Devices.SelectedItem is null)
                Devices.SelectedItem = FindDevice(reply.DeviceId);
            Message.Text = reply.Devices is { Length: > 0 }
                ? "측면 검사에 사용할 카메라를 선택하세요."
                : "Windows에서 인식한 카메라가 없습니다. USB 연결을 확인해 주세요.";
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            Message.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void ApplySelection(object sender, RoutedEventArgs e)
    {
        if (_busy || Devices.SelectedItem is not ComboBoxItem { IsEnabled: true, Tag: Cam2HeightSession.CameraDevice choice }) return;
        _saving = true;
        SetBusy(true);
        Message.Text = "연결과 수동 설정 적용을 확인하는 중입니다.";
        try
        {
            var reply = await _session.DesignateSideCameraAsync(choice.Id);
            Message.Text = reply.Message ?? _session.Height.Status;
            UpdateDeviceLabels(reply.ActiveDeviceId);
            if (reply.Ready && !reply.AlreadyActive)
                ShowSettings(null, []);
            if (!reply.Ready && FindDevice(reply.ActiveDeviceId) is { } current)
                Devices.SelectedItem = current;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            Message.Text = ex.Message;
        }
        finally
        {
            _saving = false;
            SetBusy(false);
        }
    }

    private async void ReadVideoControls(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        Message.Text = "연결된 카메라의 영상 값을 읽는 중입니다.";
        try
        {
            var reply = await _session.Height.CameraCommandAsync("read_controls", _session.CameraDeviceId);
            if (reply.Ready && reply.Controls is { } values)
                ShowSettings(reply.DeviceId, values);
            else
                ShowSettings(null, []);
            Message.Text = reply.Message ?? _session.Height.Status;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            ShowSettings(null, []);
            Message.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void SaveVideoControls(object sender, RoutedEventArgs e)
    {
        if (_busy || _videoDeviceId is null) return;
        var values = new Dictionary<string, CameraControlValue>();
        foreach (var row in _videoSettings)
        {
            if (row.ReadValue() is not { } value)
            {
                Message.Text = $"{row.Label} 값을 확인하세요. 지원 범위 {row.Range}, 간격 {Math.Max(1, row.Setting.Step)}";
                return;
            }
            values.Add(row.Setting.Name, value);
        }
        _saving = true;
        SetBusy(true);
        Message.Text = "영상 값을 적용하고 확인하는 중입니다.";
        try
        {
            var reply = await _session.Height.CameraCommandAsync("save_controls", _session.CameraDeviceId, _videoDeviceId, values);
            if (reply.Ready && reply.Controls is { } saved)
                ShowSettings(reply.DeviceId, saved);
            Message.Text = reply.Message ?? _session.Height.Status;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            Message.Text = ex.Message;
        }
        finally
        {
            _saving = false;
            SetBusy(false);
        }
    }

    private void ShowSettings(string? deviceId, IEnumerable<CameraControlSetting> values)
    {
        _videoDeviceId = deviceId;
        _videoSettings = values.Select(setting => new VideoSetting(setting)).ToArray();
        VideoSettings.ItemsSource = _videoSettings;
        VideoEditor.Visibility = _videoSettings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateApplyButton();
    }

    private ComboBoxItem? FindDevice(string? id) => id is null ? null :
        Devices.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.IsEnabled &&
            item.Tag is Cam2HeightSession.CameraDevice device &&
            StringComparer.OrdinalIgnoreCase.Equals(device.Id, id));

    private void UpdateDeviceLabels(string? activeId)
    {
        foreach (var item in Devices.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is not Cam2HeightSession.CameraDevice device)
                continue;
            string label = device.Upper ? " · 상단 검사 사용 중" :
                StringComparer.OrdinalIgnoreCase.Equals(device.Id, activeId) ? " · 사용 중" : "";
            item.Content = $"{device.DisplayName} ({device.Index}){label}";
        }
        if (Devices.SelectedItem is null && FindDevice(activeId) is { } current)
            Devices.SelectedItem = current;
    }

    private void DeviceSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateApplyButton();

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Devices.IsEnabled = RefreshButton.IsEnabled = ReadVideoButton.IsEnabled = VideoSettings.IsEnabled = !busy;
        UpdateApplyButton();
    }

    private void UpdateApplyButton()
    {
        if (ApplyButton is not null)
            ApplyButton.IsEnabled = !_busy && Devices.SelectedItem is ComboBoxItem { IsEnabled: true };
        if (SaveVideoButton is not null)
            SaveVideoButton.IsEnabled = !_busy && _videoDeviceId is not null && _videoSettings.Length > 0;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_saving) e.Cancel = true;
        base.OnClosing(e);
    }

    private sealed class VideoSetting(CameraControlSetting setting) : INotifyPropertyChanged
    {
        private bool _automatic = setting.Mode == 1;
        internal CameraControlSetting Setting => setting;
        public string Label => setting.Label;
        public string Text { get; set; } = setting.Value.ToString(CultureInfo.InvariantCulture);
        public string Range => $"{setting.Minimum}~{setting.Maximum}";
        public bool CanToggleAuto => (setting.Modes & 3) == 3;
        public bool CanEditValue => !Automatic && (setting.Modes & 2) != 0;
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Automatic
        {
            get => _automatic;
            set
            {
                if (_automatic == value) return;
                _automatic = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Automatic)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanEditValue)));
            }
        }

        internal CameraControlValue? ReadValue()
        {
            if (Automatic)
                return new CameraControlValue(setting.Value, 1);
            if (!int.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return null;
            var manual = new CameraControlValue(value, 2);
            return setting.Accepts(manual) ? manual : null;
        }
    }
}
