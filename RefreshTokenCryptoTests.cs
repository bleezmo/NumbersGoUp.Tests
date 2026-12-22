using NumbersGoUpBase.Utils;
using System.Security.Cryptography;

namespace NumbersGoUp.Tests
{
    public class RefreshTokenCryptoTests
    {
        [Fact]
        public void EncryptThenDecrypt_ReturnsOriginalToken()
        {
            var keyIV = TestConfig.NewKeyIV();
            var encrypted = RefreshTokenCrypto.EncryptToBase64("refresh-token@value", keyIV);

            Assert.NotEqual("refresh-token@value", encrypted);
            Assert.Equal("refresh-token@value", RefreshTokenCrypto.DecryptFromBase64(encrypted, keyIV));
        }

        [Fact]
        public void Decrypt_IgnoresSurroundingWhitespace()
        {
            var keyIV = TestConfig.NewKeyIV();
            var encrypted = RefreshTokenCrypto.EncryptToBase64("token", keyIV);

            Assert.Equal("token", RefreshTokenCrypto.DecryptFromBase64($"  {encrypted}\r\n", keyIV));
        }

        [Fact]
        public void Encrypt_MatchesSchwabAuthFormat()
        {
            // SchwabAuth (the Azure web app) encrypted with Aes defaults (CBC/PKCS7) through a StreamWriter.
            var key = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(16);
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            using var ms = new MemoryStream();
            using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
            using (var sw = new StreamWriter(cs))
            {
                sw.Write("token");
            }

            var keyIV = $"{Convert.ToBase64String(key)}:{Convert.ToBase64String(iv)}";
            Assert.Equal(Convert.ToBase64String(ms.ToArray()), RefreshTokenCrypto.EncryptToBase64("token", keyIV));
        }

        [Fact]
        public void Decrypt_ReadsWhatLegacyDecryptPropsReads()
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(16);
            var keyIV = $"{Convert.ToBase64String(key)}:{Convert.ToBase64String(iv)}";
            var encrypted = RefreshTokenCrypto.EncryptToBase64("token", keyIV);

            Assert.Equal("token", new DecryptProps(Convert.FromBase64String(encrypted), key, iv).Decrypt());
        }

        [Fact]
        public void Decrypt_WithDifferentKey_Throws()
        {
            var encrypted = RefreshTokenCrypto.EncryptToBase64("token", TestConfig.NewKeyIV());

            Assert.ThrowsAny<CryptographicException>(() => RefreshTokenCrypto.DecryptFromBase64(encrypted, TestConfig.NewKeyIV()));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("no-separator")]
        [InlineData(":onlyiv")]
        [InlineData("onlykey:")]
        [InlineData("a:b:c")]
        public void InvalidKeyIV_Throws(string keyIV)
        {
            Assert.Throws<ArgumentException>(() => RefreshTokenCrypto.EncryptToBase64("token", keyIV));
        }
    }
}
