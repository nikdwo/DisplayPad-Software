using System.Windows;
using DisplayPad.Host.Services;
using DisplayPad.Host.ViewModels;

namespace DisplayPad.Host;

public partial class RemoteSettingsWindow : Window
{
    private readonly MainViewModel _viewModel;

    public RemoteSettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        HostBox.Text = viewModel.AgentHost;
        PortBox.Text = viewModel.AgentPort.ToString();
        TokenBox.Text = viewModel.AgentToken;
        FingerprintBox.Text = viewModel.AgentCertificateFingerprint;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(Loc.Get("MsgInvalidPort"), Loc.Get("MsgRemoteTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!ActionDispatcher.TryGetAddress(HostBox.Text, port, out var address))
        {
            MessageBox.Show(Loc.Get("ErrorRemoteInvalidAddress"), Loc.Get("MsgRemoteTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var result = _viewModel.TrySave(config =>
        {
            config.AgentHost = address.Host;
            config.AgentPort = port;
            config.AgentToken = TokenBox.Text.Trim();
            config.AgentCertificateFingerprint = FingerprintBox.Text.Trim();
        });
        if (!result.Success)
        {
            MessageBox.Show(this, _viewModel.StatusMessage, Loc.Get("MsgRemoteTitle"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
