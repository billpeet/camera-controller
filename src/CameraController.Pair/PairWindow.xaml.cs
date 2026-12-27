using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CameraController.Pair;

public partial class PairWindow : Window
{
    public PairWindow() => InitializeComponent();

    void OnLoaded(object sender, RoutedEventArgs e) => Code.Focus();

    void ValidateInput(object sender, TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsAsciiDigit);

    void ValidatePaste(object sender, DataObjectPastingEventArgs e)
    {
        e.CancelCommand();
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string value) return;
        var digits = string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        if (digits.Length == 6 && digits.All(char.IsAsciiDigit))
        {
            Code.Text = digits;
            Code.CaretIndex = 6;
        }
        else ShowError("Paste the six digits from the browser.");
    }

    void CodeChanged(object sender, TextChangedEventArgs e)
    {
        Error.Visibility = Visibility.Collapsed;
        Approve.IsEnabled = Code.Text.Length == 6 && Code.Text.All(char.IsAsciiDigit);
    }

    void ShowError(string message)
    {
        Error.Text = message;
        Error.Visibility = Visibility.Visible;
        Code.Focus();
        Code.SelectAll();
    }

    async void OnApprove(object sender, RoutedEventArgs e)
    {
        var code = Code.Text;
        if (!Approve.IsEnabled || code.Length != 6 || !code.All(char.IsAsciiDigit)) return;
        Code.IsReadOnly = true;
        Approve.IsEnabled = false;
        Approve.Content = "Checking…";
        try
        {
            var args = Environment.GetCommandLineArgs();
            var pipeName = args is [_, "--simulate", var port] && ushort.TryParse(port, out var number)
                ? $"CameraController.Simulation.{number}" : "CameraController.Pair";
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeAccessRights.ReadWrite,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await pipe.ConnectAsync(3000, timeout.Token);
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(Owner.IsChecked == true ? "!" + code : code), timeout.Token);
            byte[] result = new byte[1];
            await pipe.ReadExactlyAsync(result, timeout.Token);
            if (result[0] != 1)
            {
                ShowError("That code is invalid or expired. Check the browser and try again.");
                return;
            }

            Code.Clear();
            Owner.IsChecked = false;
            Entry.Visibility = Visibility.Collapsed;
            Success.Visibility = Visibility.Visible;
        }
        catch (UnauthorizedAccessException)
        {
            ShowError("Sign in to Windows on the camera PC to approve a device.");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            ShowError("Cannot reach Camera Controller. Check that the service is running on this PC.");
        }
        finally
        {
            Code.IsReadOnly = false;
            Approve.IsEnabled = Code.Text.Length == 6;
            Approve.Content = "Pair device";
        }
    }

    void OnAnother(object sender, RoutedEventArgs e)
    {
        Success.Visibility = Visibility.Collapsed;
        Entry.Visibility = Visibility.Visible;
        Code.Focus();
    }

    void OnDone(object sender, RoutedEventArgs e) => Close();
}
