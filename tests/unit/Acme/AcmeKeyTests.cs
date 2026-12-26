using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmrutiBase.Acme;

namespace SmrutiBase.Tests.Acme;

/// <summary>
/// The signed requests of automatic HTTPS, with the keys and expected texts of Go's own tests
/// (golang.org/x/crypto/acme/jws_test.go, v0.62.0).
/// </summary>
public class AcmeKeyTests
{
    private const string Rsa = """
        -----BEGIN RSA PRIVATE KEY-----
        MIIEowIBAAKCAQEA4xgZ3eRPkwoRvy7qeRUbmMDe0V+xH9eWLdu0iheeLlrmD2mq
        WXfP9IeSKApbn34g8TuAS9g5zhq8ELQ3kmjr+KV86GAMgI6VAcGlq3QrzpTCf/30
        Ab7+zawrfRaFONa1HwEzPY1KHnGVkxJc85gNkwYI9SY2RHXtvln3zs5wITNrdosq
        EXeaIkVYBEhbhNu54pp3kxo6TuWLi9e6pXeWetEwmlBwtWZlPoib2j3TxLBksKZf
        oyFyek380mHgJAumQ/I2fjj98/97mk3ihOY4AgVdCDj1z/GCoZkG5Rq7nbCGyosy
        KWyDX00Zs+nNqVhoLeIvXC4nnWdJMZ6rogxyQQIDAQABAoIBACIEZTOI1Kao9nmV
        9IeIsuaR1Y61b9neOF/MLmIVIZu+AAJFCMB4Iw11FV6sFodwpEyeZhx2WkpWVN+H
        r19eGiLX3zsL0DOdqBJoSIHDWCCMxgnYJ6nvS0nRxX3qVrBp8R2g12Ub+gNPbmFm
        ecf/eeERIVxfifd9VsyRu34eDEvcmKFuLYbElFcPh62xE3x12UZvV/sN7gXbawpP
        G+w255vbE5MoaKdnnO83cTFlcHvhn24M/78qP7Te5OAeelr1R89kYxQLpuGe4fbS
        zc6E3ym5Td6urDetGGrSY1Eu10/8sMusX+KNWkm+RsBRbkyKq72ks/qKpOxOa+c6
        9gm+Y8ECgYEA/iNUyg1ubRdH11p82l8KHtFC1DPE0V1gSZsX29TpM5jS4qv46K+s
        8Ym1zmrORM8x+cynfPx1VQZQ34EYeCMIX212ryJ+zDATl4NE0I4muMvSiH9vx6Xc
        7FmhNnaYzPsBL5Tm9nmtQuP09YEn8poiOJFiDs/4olnD5ogA5O4THGkCgYEA5MIL
        qWYBUuqbEWLRtMruUtpASclrBqNNsJEsMGbeqBJmoMxdHeSZckbLOrqm7GlMyNRJ
        Ne/5uWRGSzaMYuGmwsPpERzqEvYFnSrpjW5YtXZ+JtxFXNVfm9Z1gLLgvGpOUCIU
        RbpoDckDe1vgUuk3y5+DjZihs+rqIJ45XzXTzBkCgYBWuf3segruJZy5rEKhTv+o
        JqeUvRn0jNYYKFpLBeyTVBrbie6GkbUGNIWbrK05pC+c3K9nosvzuRUOQQL1tJbd
        4gA3oiD9U4bMFNr+BRTHyZ7OQBcIXdz3t1qhuHVKtnngIAN1p25uPlbRFUNpshnt
        jgeVoHlsBhApcs5DUc+pyQKBgDzeHPg/+g4z+nrPznjKnktRY1W+0El93kgi+J0Q
        YiJacxBKEGTJ1MKBb8X6sDurcRDm22wMpGfd9I5Cv2v4GsUsF7HD/cx5xdih+G73
        c4clNj/k0Ff5Nm1izPUno4C+0IOl7br39IPmfpSuR6wH/h6iHQDqIeybjxyKvT1G
        N0rRAoGBAKGD+4ZI/E1MoJ5CXB8cDDMHagbE3cq/DtmYzE2v1DFpQYu5I4PCm5c7
        EQeIP6dZtv8IMgtGIb91QX9pXvP0aznzQKwYIA8nZgoENCPfiMTPiEDT9e/0lObO
        9XWsXpbSTsRPj0sv1rB+UzBJ0PgjK4q2zOF0sNo7b1+6nlM3BWPx
        -----END RSA PRIVATE KEY-----
        """;
    private const string Ec256 = """
        -----BEGIN EC PRIVATE KEY-----
        MHcCAQEEIK07hGLr0RwyUdYJ8wbIiBS55CjnkMD23DWr+ccnypWLoAoGCCqGSM49
        AwEHoUQDQgAE5lhEug5xK4xBDZ2nAbaxLtaLiv85bxJ7ePd1dkO23HThqIrvawF5
        QAaS/RNouybCiRhRjI3EaxLkQwgrCw0gqQ==
        -----END EC PRIVATE KEY-----
        """;
    private const string Ec384 = """
        -----BEGIN EC PRIVATE KEY-----
        MIGkAgEBBDAQ4lNtXRORWr1bgKR1CGysr9AJ9SyEk4jiVnlUWWUChmSNL+i9SLSD
        Oe/naPqXJ6CgBwYFK4EEACKhZANiAAQzKtj+Ms0vHoTX5dzv3/L5YMXOWuI5UKRj
        JigpahYCqXD2BA1j0E/2xt5vlPf+gm0PL+UHSQsCokGnIGuaHCsJAp3ry0gHQEke
        WYXapUUFdvaK1R2/2hn5O+eiQM8YzCg=
        -----END EC PRIVATE KEY-----
        """;
    private const string Ec521 = """
        -----BEGIN EC PRIVATE KEY-----
        MIHcAgEBBEIBSNZKFcWzXzB/aJClAb305ibalKgtDA7+70eEkdPt28/3LZMM935Z
        KqYHh/COcxuu3Kt8azRAUz3gyr4zZKhlKUSgBwYFK4EEACOhgYkDgYYABAHUNKbx
        7JwC7H6pa2sV0tERWhHhB3JmW+OP6SUgMWryvIKajlx73eS24dy4QPGrWO9/ABsD
        FqcRSkNVTXnIv6+0mAF25knqIBIg5Q8M9BnOu9GGAchcwt3O7RDHmqewnJJDrbjd
        GGnm6rb+NnWR9DIopM0nKNkToWoF/hzopxu4Ae/GsQ==
        -----END EC PRIVATE KEY-----
        """;
    private const string Account = "https://example.org/account/1";

    private static (string Protected, string Payload, string Signature) Sign(string pem, string? payload, string? account, string nonce)
    {
        using var key = AcmeKey.FromPem(pem)!;
        using var json = JsonDocument.Parse(key.SignRequest(payload, account, nonce, "url"));
        string Member(string name) => json.RootElement.GetProperty(name).GetString()!;
        return (Member("protected"), Member("payload"), Member("signature"));
    }

    [Fact]
    public void AnRsaRequestIsGos()
    {
        var (head, payload, signature) = Sign(Rsa, """{"Msg":"Hello JWS"}""", null, "nonce");
        Assert.Equal("eyJhbGciOiJSUzI1NiIsImp3ayI6eyJlIjoiQVFBQiIsImt0eSI6IlJTQSIsIm4iOiI0eGdaM2VSUGt3b1J2eTdxZVJVYm1NRGUwVi14SDllV0xkdTBpaGVlTGxybUQybXFXWGZQOUllU0tBcGJuMzRnOFR1QVM5ZzV6aHE4RUxRM2ttanItS1Y4NkdBTWdJNlZBY0dscTNRcnpwVENmXzMwQWI3LXphd3JmUmFGT05hMUh3RXpQWTFLSG5HVmt4SmM4NWdOa3dZSTlTWTJSSFh0dmxuM3pzNXdJVE5yZG9zcUVYZWFJa1ZZQkVoYmhOdTU0cHAza3hvNlR1V0xpOWU2cFhlV2V0RXdtbEJ3dFdabFBvaWIyajNUeExCa3NLWmZveUZ5ZWszODBtSGdKQXVtUV9JMmZqajk4Xzk3bWszaWhPWTRBZ1ZkQ0RqMXpfR0NvWmtHNVJxN25iQ0d5b3N5S1d5RFgwMFpzLW5OcVZob0xlSXZYQzRubldkSk1aNnJvZ3h5UVEifSwibm9uY2UiOiJub25jZSIsInVybCI6InVybCJ9", head);
        Assert.Equal("eyJNc2ciOiJIZWxsbyBKV1MifQ", payload);
        Assert.Equal("YFyl_xz1E7TR-3E1bIuASTr424EgCvBHjt25WUFC2VaDjXYV0Rj_Hd3dJ_2IRqBrXDZZ2n4ZeA_4mm3QFwmwyeDwe2sWElhb82lCZ8iXuFnjeOmSOjx-nWwPa5ibCXzLq13zZ-OBV1Z4oN_TuailQeRoSfA3nO8gG52mv1x2OMQ5MAFtt8jcngBLzts4AyhI6mBJ2w7Yaj3ZCriqDWA3GLFvvHdW1Ba9Z01wtGT2CuZI7DUk_6Qj1b3BkBGcoKur5C9ibUJtCkABwBMvBQNyD3MmXsrRFRTgvVlyU_yMaucYm7nmzEr_2PaQ50rFt_9qOfJ4sfbLtG1Wwae57BQx1g", signature);
    }

    [Theory]
    [InlineData("nonce", "eyJhbGciOiJFUzI1NiIsImtpZCI6Imh0dHBzOi8vZXhhbXBsZS5vcmcvYWNjb3VudC8xIiwibm9uY2UiOiJub25jZSIsInVybCI6InVybCJ9")]
    [InlineData("", "eyJhbGciOiJFUzI1NiIsImtpZCI6Imh0dHBzOi8vZXhhbXBsZS5vcmcvYWNjb3VudC8xIiwidXJsIjoidXJsIn0")]
    public void ARequestOfAnAccountNamesItInPlaceOfItsKey(string nonce, string expected)
    {
        var (head, payload, signature) = Sign(Ec256, """{"Msg":"Hello JWS"}""", Account, nonce);
        Assert.Equal(expected, head);
        using var key = ECDsa.Create();
        key.ImportFromPem(Ec256);
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(head + "." + payload), Base64Url.DecodeFromChars(signature), HashAlgorithmName.SHA256));
    }

    [Fact]
    public void ARequestThatOnlyAsksHasNoPayload() => Assert.Equal("", Sign(Ec256, null, Account, "nonce").Payload);

    [Theory]
    [InlineData(Ec256, "ES256", "P-256", "5lhEug5xK4xBDZ2nAbaxLtaLiv85bxJ7ePd1dkO23HQ", "4aiK72sBeUAGkv0TaLsmwokYUYyNxGsS5EMIKwsNIKk")]
    [InlineData(Ec384, "ES384", "P-384", "MyrY_jLNLx6E1-Xc79_y-WDFzlriOVCkYyYoKWoWAqlw9gQNY9BP9sbeb5T3_oJt", "Dy_lB0kLAqJBpyBrmhwrCQKd68tIB0BJHlmF2qVFBXb2itUdv9oZ-TvnokDPGMwo")]
    [InlineData(Ec521, "ES512", "P-521", "AdQ0pvHsnALsfqlraxXS0RFaEeEHcmZb44_pJSAxavK8gpqOXHvd5Lbh3LhA8atY738AGwMWpxFKQ1VNeci_r7SY", "AXbmSeogEiDlDwz0Gc670YYByFzC3c7tEMeap7CckkOtuN0Yaebqtv42dZH0MiikzSco2ROhagX-HOinG7gB78ax")]
    public void EveryCurveIsWrittenAsGoWritesIt(string pem, string algorithm, string curve, string x, string y)
    {
        using var head = JsonDocument.Parse(Base64Url.DecodeFromChars(Sign(pem, "{}", null, "nonce").Protected));
        Assert.Equal(["alg", "jwk", "nonce", "url"], head.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(algorithm, head.RootElement.GetProperty("alg").GetString());
        Assert.Equal($$"""{"crv":"{{curve}}","kty":"EC","x":"{{x}}","y":"{{y}}"}""", head.RootElement.GetProperty("jwk").GetRawText());
    }

    [Theory]
    [InlineData(Rsa, "6nicxzh6WETQlrvdchkz-U3e3DOQZ4heJKU63rfqMqQ")]
    [InlineData(Ec256, "zedj-Bd1Zshp8KLePv2MB-lJ_Hagp7wAwdkA0NUTniU")]
    public void TheThumbprintIsGos(string pem, string expected)
    {
        using var key = AcmeKey.FromPem(pem)!;
        Assert.Equal(expected, key.Thumbprint());
    }

    [Theory]
    [InlineData(Rsa)]
    [InlineData(Ec256)]
    [InlineData(Ec384)]
    [InlineData(Ec521)]
    public void AKeyIsStoredAsOpenSslAndGoStoreIt(string pem)
    {
        using var key = AcmeKey.FromPem(pem)!;
        Assert.Equal(pem.ReplaceLineEndings("\n") + "\n", key.ToPem());
    }

    [Fact]
    public void OtherWrappingsAreRead()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        using var a = AcmeKey.FromPem(ec.ExportPkcs8PrivateKeyPem());
        using var b = AcmeKey.FromPem(rsa.ExportPkcs8PrivateKeyPem());
        Assert.False(a!.IsRsa);
        Assert.True(b!.IsRsa);
    }

    [Theory]
    [InlineData("")]
    [InlineData("damaged")]
    [InlineData("-----BEGIN EC PRIVATE KEY-----\nAAAA\n-----END EC PRIVATE KEY-----\n")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n")]
    public void ADamagedKeyIsNoKey(string pem) => Assert.Null(AcmeKey.FromPem(pem));

    [Fact]
    public void A_busy_key_store_is_asked_again()
    {
        var asked = 0;
        Assert.Equal("made", AcmeKey.TryAgain(3, 1, () => ++asked < 3 ? throw new System.Security.Cryptography.CryptographicException("An internal error has occurred.") : "made"));
        Assert.Equal(3, asked);

        // but not for ever, and only for what the key store says
        asked = 0;
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => AcmeKey.TryAgain<string>(3, 1, () => { asked++; throw new System.Security.Cryptography.CryptographicException("no"); }));
        Assert.Equal(3, asked);
        asked = 0;
        Assert.Throws<InvalidOperationException>(() => AcmeKey.TryAgain<string>(3, 1, () => { asked++; throw new InvalidOperationException(); }));
        Assert.Equal(1, asked);
    }
}
