namespace AdaPanel.Core.Dtos.Ftp;

public sealed class CreateFtpUserRequest
{
    public string UserName { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public string SiteName { get; set; } = string.Empty;

    public string HomePath { get; set; } = string.Empty;

    /// <summary>
    /// true: hesap Windows'ta ZATEN VARSA çalışan parolasına dokunulmaz (yedekten geri yükleme rastgele parola verir;
    /// onu var olan hesaba yazmak çalışan FTP'yi bozar). Yeni açılan hesapta parola yine uygulanır.
    /// </summary>
    public bool KeepExistingPassword { get; set; }
}
