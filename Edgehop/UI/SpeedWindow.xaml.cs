using System.Globalization;
using System.Windows;
using Edgehop.Config;
using Edgehop.Input;

namespace Edgehop.UI;

/// <summary>
/// Server: a client's pointer and scroll speed (dev-plan.md, Phase 10). Saved and applied on every change, so the
/// user can move over to the client and try it while the dialog is open.
/// </summary>
public partial class SpeedWindow : Window
{
    private readonly ConfigurationManager _configuration;
    private readonly InputCapture _capture;
    private readonly Guid _deviceId;
    private readonly bool _loaded;

    public SpeedWindow(ConfigurationManager configuration, InputCapture capture, Guid deviceId)
    {
        InitializeComponent();
        _configuration = configuration;
        _capture = capture;
        _deviceId = deviceId;

        var device = configuration.Config.PairedDevices.Find(d => d.DeviceId == deviceId);
        Title = $"Speed on {device?.Name ?? "this computer"}";
        PointerSlider.Minimum = AppConfig.MinPointerSpeed;
        PointerSlider.Maximum = AppConfig.MaxPointerSpeed;
        PointerSlider.Value = device?.PointerSpeed ?? 1;
        WheelSlider.Minimum = AppConfig.MinWheelSpeed;
        WheelSlider.Maximum = AppConfig.MaxWheelSpeed;
        WheelSlider.Value = device?.WheelSpeed ?? 1;
        ShowValues();
        _loaded = true;
    }

    /// <summary>"1.5×".</summary>
    public static string Format(double speed) => string.Create(CultureInfo.CurrentCulture, $"{speed:0.0}×");

    private void Speed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded)
            return;

        ShowValues();
        _configuration.SetClientSpeeds(_deviceId, Math.Round(PointerSlider.Value, 1), Math.Round(WheelSlider.Value, 1));
        _capture.Refresh(); // applies at once if this client has control
    }

    private void ShowValues()
    {
        PointerValue.Text = Format(PointerSlider.Value);
        WheelValue.Text = Format(WheelSlider.Value);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        PointerSlider.Value = 1;
        WheelSlider.Value = 1;
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();
}
