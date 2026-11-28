using System.Windows;
using System.Windows.Threading;
using Kvieta.App.Services;
using Kvieta.Core.Models;

namespace Kvieta.App;

public partial class ManagerDeviceApprovalWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DateTimeOffset _expiresAtUtc;
    private readonly bool _transfer;
    private Func<Task<bool>>? _confirmEnrollment;
    private Action? _confirmTransfer;
    private string? _proposalDevice;
    private bool _transferConfirmed;

    public ManagerDeviceApprovalWindow(
        Uri recoveryUri,
        DateTimeOffset expiresAtUtc,
        bool enrollment = false,
        string? verificationCode = null,
        bool transfer = false)
    {
        InitializeComponent();
        ArgumentNullException.ThrowIfNull(recoveryUri);
        _expiresAtUtc = expiresAtUtc;
        _transfer = transfer;
        bool english = LocalizationService.CurrentLanguage == LanguagePreference.English;
        TitleText.Text = transfer
            ? english ? "Transfer manager phone" : "Yönetici telefonunu aktar"
            : enrollment
            ? english ? "Pair manager phone" : "Yönetici telefonunu eşleştir"
            : english ? "Approve with manager phone" : "Yönetici telefonuyla onayla";
        DescriptionText.Text = transfer
            ? english
                ? "Open the secure page on the new phone and compare its code. Then scan the same QR with the enrolled phone."
                : "Güvenli sayfayı yeni telefonda aç ve kodu karşılaştır. Sonra aynı QR'ı kayıtlı telefonla tara."
            : enrollment
            ? english
                ? "Scan this QR code with the phone camera. The secure page creates the manager key in this browser."
                : "QR kodu telefon kamerasıyla tara. Güvenli sayfa yönetici anahtarını bu tarayıcıda oluşturur."
            : english
                ? "Scan this QR code with the enrolled phone and approve the PIN reset on the secure page."
                : "QR kodu kayıtlı telefonla tara ve güvenli sayfada PIN sıfırlamayı onayla.";
        CopyButton.Content = english ? "Copy address" : "Adresi kopyala";
        CancelButton.Content = english ? "Cancel" : "Vazgeç";
        ConfirmEnrollmentButton.Content = transfer
            ? english ? "Codes match · Continue" : "Kodlar eşleşiyor · Devam et"
            : english ? "Codes match · Pair" : "Kodlar eşleşiyor · Eşleştir";
        UriBox.Text = recoveryUri.AbsoluteUri;
        VerificationCodeText.Text = verificationCode ?? string.Empty;
        QrImage.Source = QrCodeImageService.Create(recoveryUri.AbsoluteUri);
        _timer.Tick += Timer_Tick;
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        UpdateRemaining();
    }

    public void Complete(bool accepted)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible)
            {
                DialogResult = accepted;
            }
        });
    }

    public void ConfigureEnrollmentConfirmation(Func<Task<bool>> confirmEnrollment)
    {
        _confirmEnrollment = confirmEnrollment ?? throw new ArgumentNullException(nameof(confirmEnrollment));
    }

    public void ConfigureTransferConfirmation(Action confirmTransfer) => _confirmTransfer = confirmTransfer;

    public void ShowEnrollmentProposal(string verificationCode, string deviceName)
    {
        Dispatcher.InvokeAsync(() =>
        {
            VerificationCodeText.Text = verificationCode;
            ConfirmEnrollmentButton.Visibility = Visibility.Visible;
            _proposalDevice = deviceName;
            UpdateRemaining();
        });
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_expiresAtUtc <= DateTimeOffset.UtcNow)
        {
            _timer.Stop();
            DialogResult = false;
            return;
        }

        UpdateRemaining();
    }

    private void UpdateRemaining()
    {
        int seconds = Math.Max(0, (int)Math.Ceiling((_expiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds));
        bool english = LocalizationService.CurrentLanguage == LanguagePreference.English;
        string status = _proposalDevice is not null && !_transferConfirmed
            ? english ? $"Compare this code with {_proposalDevice} before continuing."
                : $"Devam etmeden önce bu kodu {_proposalDevice} ile karşılaştır."
            : _transfer && !_transferConfirmed
                ? english ? "Waiting for the new phone" : "Yeni telefon bekleniyor"
                : english ? "Waiting for the enrolled phone" : "Kayıtlı telefon bekleniyor";
        StatusText.Text = english ? $"{status} · {seconds} seconds remaining" : $"{status} · {seconds} saniye kaldı";
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => System.Windows.Clipboard.SetText(UriBox.Text);
    private async void ConfirmEnrollment_Click(object sender, RoutedEventArgs e)
    {
        if (_confirmTransfer is not null)
        {
            _confirmTransfer();
            _transferConfirmed = true;
            ConfirmEnrollmentButton.Visibility = Visibility.Collapsed;
            UpdateRemaining();
            return;
        }

        if (_confirmEnrollment is null) return;
        ConfirmEnrollmentButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        bool accepted = await _confirmEnrollment();
        if (IsVisible) DialogResult = accepted;
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
