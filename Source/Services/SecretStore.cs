using System;
using System.Security.Cryptography;
using System.Text;
using MCP.Core;

namespace MCP.Services
{
    /// <summary>Protects secrets (the Anthropic API key) so they never sit in plain text on disk.</summary>
    public interface ISecretStore
    {
        bool HasApiKey { get; }

        /// <summary>The decrypted key, or null. Only the chat companion launcher should call this.</summary>
        string GetApiKey();

        void SaveApiKey(string apiKey);

        void ClearApiKey();
    }

    /// <summary>
    /// DPAPI (CurrentUser scope): the encrypted key in %AppData%\MCP\settings.json can only be
    /// decrypted by the same Windows user on the same machine. Falls back to the
    /// ANTHROPIC_API_KEY environment variable when nothing is stored.
    /// </summary>
    public sealed class SecretStore : ISecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Hady.MCP.Revit.ClaudeApiKey");

        private static McpSettings Settings => McpHost.Current.Settings;

        public bool HasApiKey => !string.IsNullOrEmpty(GetApiKey());

        public string GetApiKey()
        {
            var stored = Settings.ClaudeApiKeyProtected;
            if (!string.IsNullOrEmpty(stored))
            {
                try
                {
                    var bytes = ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(bytes);
                }
                catch (Exception ex) when (ex is CryptographicException || ex is FormatException)
                {
                    Logger.Warn("Stored API key could not be decrypted (different user or machine); please enter it again.");
                }
            }

            var env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
            return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
        }

        public void SaveApiKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("API key is empty.", nameof(apiKey));
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()), Entropy, DataProtectionScope.CurrentUser);
            Settings.ClaudeApiKeyProtected = Convert.ToBase64String(encrypted);
            Settings.Save();
        }

        public void ClearApiKey()
        {
            Settings.ClaudeApiKeyProtected = null;
            Settings.Save();
        }
    }
}
