using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SideBySide.Modules.DirectConnect;

/// <summary>
/// LocalSend에서 이 PC의 신원: 자체 서명 인증서. 상대는 인증서의 SHA-256 지문으로 기기를 기억하므로 한 번 만들면 계속 쓴다.
/// 공식 앱이 만드는 것과 같은 모양(RSA-2048, CN=LocalSend User, 확장 없음)이라 앱의 검증기를 그대로 통과한다.
/// </summary>
internal static class LocalSendIdentity
{
    public static X509Certificate2 Create()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=LocalSend User", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        // 휴대폰 시계가 틀려도 '기간 밖'이 되지 않게 넉넉히
        using var ephemeral = request.CreateSelfSigned(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2099, 12, 31, 0, 0, 0, TimeSpan.Zero));
        return FromPfx(ephemeral.Export(X509ContentType.Pfx));
    }

    /// <summary>설정에 넣을 문자열. 개인 키는 이 Windows 사용자만 풀 수 있게 DPAPI로 암호화한다.</summary>
    public static string Save(X509Certificate2 certificate)
        => Convert.ToBase64String(ProtectedData.Protect(certificate.Export(X509ContentType.Pfx), null, DataProtectionScope.CurrentUser));

    /// <summary>읽을 수 없으면(다른 PC에서 옮긴 설정 등) null → 새로 만든다.</summary>
    public static X509Certificate2? Load(string? saved)
    {
        if (string.IsNullOrEmpty(saved)) return null;
        try
        {
            var certificate = FromPfx(ProtectedData.Unprotect(Convert.FromBase64String(saved), null, DataProtectionScope.CurrentUser));
            if (certificate.HasPrivateKey) return certificate;
            certificate.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    public static string Fingerprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>Windows TLS(Schannel)는 메모리에만 있는 키를 쓰지 못한다 → EphemeralKeySet 없이 불러온다.</summary>
    private static X509Certificate2 FromPfx(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
}
