using System.Drawing;
using System.Windows.Forms;
using QRCoder;
using RemoteDesktop.Shared.Security;

namespace RemoteDesktop.Host;

/// <summary>
/// Turn on two-step verification: shows a QR code (and the key as text) for an authenticator app,
/// then asks for one code to prove the app was set up before the secret is saved.
/// Returns the Base32 secret, or null if cancelled.
/// </summary>
internal static class TwoFactorDialog
{
    public static string? Enroll(string account)
    {
        string secret = Totp.NewSecret();
        string uri = Totp.ProvisioningUri(secret, account);

        using var form = new Form
        {
            Text = "Verifikasi dua langkah (2FA)",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false, MinimizeBox = false,
            ClientSize = new Size(420, 560),
            Font = new Font("Segoe UI", 9.5f),
            TopMost = true,
        };
        var info = new Label
        {
            Text = "1. Buka Google Authenticator / Microsoft Authenticator di HP.\n" +
                   "2. Tambah akun → pindai kode QR ini (atau masukkan kunci di bawah).\n" +
                   "3. Ketik kode 6 digit yang muncul, lalu Aktifkan.",
            AutoSize = false, Location = new Point(16, 12), Size = new Size(388, 64),
        };
        byte[] png;
        using (var gen = new QRCodeGenerator())
        using (var data = gen.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M))
            png = new PngByteQRCode(data).GetGraphic(8);
        var qr = new PictureBox
        {
            Image = Image.FromStream(new MemoryStream(png)),
            SizeMode = PictureBoxSizeMode.Zoom,
            Location = new Point(70, 80), Size = new Size(280, 280),
        };
        var keyBox = new TextBox
        {
            Text = string.Join(" ", Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4)))),
            ReadOnly = true, Location = new Point(16, 372), Size = new Size(388, 26), TextAlign = HorizontalAlignment.Center,
        };
        var codeLabel = new Label { Text = "Kode 6 digit dari aplikasi:", Location = new Point(16, 412), AutoSize = true };
        var codeBox = new TextBox { Location = new Point(16, 436), Size = new Size(388, 30), MaxLength = 7, Font = new Font("Segoe UI", 14f), TextAlign = HorizontalAlignment.Center };
        var status = new Label { Location = new Point(16, 474), Size = new Size(388, 22), ForeColor = Color.Firebrick };
        var ok = new Button { Text = "Aktifkan", Location = new Point(228, 512), Size = new Size(84, 32) };
        var cancel = new Button { Text = "Batal", Location = new Point(320, 512), Size = new Size(84, 32), DialogResult = DialogResult.Cancel };
        string? result = null;
        long last = 0;
        ok.Click += (_, _) =>
        {
            if (Totp.Verify(secret, codeBox.Text, DateTimeOffset.UtcNow, ref last)) { result = secret; form.DialogResult = DialogResult.OK; }
            else status.Text = "Kode salah. Pastikan jam HP dan PC benar, lalu coba kode terbaru.";
        };
        form.Controls.AddRange(new Control[] { info, qr, keyBox, codeLabel, codeBox, status, ok, cancel });
        form.AcceptButton = ok; form.CancelButton = cancel;
        form.ShowDialog();
        return result;
    }
}
