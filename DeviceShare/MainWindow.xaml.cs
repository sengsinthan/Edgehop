using System.Globalization;
using System.Windows;
using DeviceShare.Config;
using DeviceShare.Security;

namespace DeviceShare;

public partial class MainWindow : Window
{
    public MainWindow(AppConfig config, CertificateStore certificate)
    {
        InitializeComponent();

        NameText.Text = config.DisplayName;
        DeviceIdText.Text = config.DeviceId.ToString();
        FingerprintText.Text = certificate.ShortFingerprint;
        FingerprintText.ToolTip = certificate.Fingerprint;
        PortText.Text = config.Port.ToString(CultureInfo.InvariantCulture);
    }
}
