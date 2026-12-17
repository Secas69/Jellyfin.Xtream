// Copyright (C) 2022  Kevin Jilissen

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Issues and verifies encrypted tokens for the plugin relay endpoints so that Jellyfin clients and FFmpeg can
/// fetch streams, playlist entries and artwork without elevation, while provider URLs and credentials never
/// leave the server in readable form.
/// </summary>
public sealed class RelayTokenService
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxTokenLength = 8192;
    private const int MaxExtensionLength = 16;
    private const int MaxUrlLength = 3072;
    private const string CatchupStartFormat = "yyyy'-'MM'-'dd':'HH'-'mm";

    private readonly byte[] _key;
    private readonly ILogger<RelayTokenService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayTokenService"/> class, loading or creating the plugin
    /// encryption key from the plugin data directory.
    /// </summary>
    /// <param name="configurationManager">Instance of the <see cref="IConfigurationManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    public RelayTokenService(IConfigurationManager configurationManager, ILogger<RelayTokenService> logger)
    {
        _logger = logger;
        string path = Path.Combine(configurationManager.CommonApplicationPaths.DataPath, "xtream", "relay.key");
        _key = LoadOrCreateKey(path);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayTokenService"/> class with an explicit key.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <param name="key">The AES encryption key.</param>
    internal RelayTokenService(ILogger<RelayTokenService> logger, byte[] key)
    {
        _logger = logger;
        _key = key;
    }

    /// <summary>
    /// Creates an encrypted token for a provider stream.
    /// </summary>
    /// <param name="type">The stream type.</param>
    /// <param name="id">The Xtream stream identifier.</param>
    /// <param name="extension">The optional container extension.</param>
    /// <param name="start">The optional catch-up start time.</param>
    /// <param name="durationMinutes">The catch-up duration in minutes.</param>
    /// <returns>The encrypted token.</returns>
    public string CreateStreamToken(StreamType type, int id, string? extension, DateTime? start, int durationMinutes)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "The stream identifier must be positive.");
        }

        string? safeExtension = !string.IsNullOrEmpty(extension) && IsSafeExtension(extension) ? extension : null;
        int safeDuration = Math.Max(0, durationMinutes);
        string startText = start?.ToString(CatchupStartFormat, CultureInfo.InvariantCulture) ?? string.Empty;
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"s|{(int)type}|{id}|{safeExtension ?? string.Empty}|{startText}|{safeDuration}");
        return Protect(payload);
    }

    /// <summary>
    /// Creates an encrypted token for an HTTP(S) provider URL.
    /// </summary>
    /// <param name="url">The absolute provider URL.</param>
    /// <param name="token">The encrypted token when the URL is valid.</param>
    /// <returns>True when the URL is a supported provider URL.</returns>
    public bool TryCreateUrlToken(string? url, out string token)
    {
        token = string.Empty;
        if (!IsSupportedUrl(url, out string? validUrl))
        {
            return false;
        }

        token = Protect("u|" + validUrl);
        return true;
    }

    /// <summary>
    /// Verifies a stream token and returns the stream it describes.
    /// </summary>
    /// <param name="token">The token from the relay request.</param>
    /// <param name="target">The stream target when the token is valid.</param>
    /// <returns>True when the token is valid and describes a stream.</returns>
    public bool TryReadStreamToken(string token, out RelayStreamTarget? target)
    {
        target = null;
        if (!TryUnprotect(token, out string payload))
        {
            return false;
        }

        string[] parts = payload.Split('|');
        if (parts.Length != 6 || !string.Equals(parts[0], "s", StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int typeValue)
            || !Enum.IsDefined((StreamType)typeValue)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            || id <= 0
            || !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int durationMinutes)
            || durationMinutes < 0)
        {
            return false;
        }

        string extension = parts[3];
        if (extension.Length > 0 && !IsSafeExtension(extension))
        {
            return false;
        }

        DateTime? start = null;
        if (parts[4].Length > 0)
        {
            if (!DateTime.TryParseExact(
                parts[4],
                CatchupStartFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime parsedStart))
            {
                return false;
            }

            start = parsedStart;
        }

        target = new RelayStreamTarget(
            (StreamType)typeValue,
            id,
            extension.Length > 0 ? extension : null,
            start,
            durationMinutes);
        return true;
    }

    /// <summary>
    /// Verifies a URL token and returns the provider URL it describes.
    /// </summary>
    /// <param name="token">The token from the relay request.</param>
    /// <param name="url">The provider URL when the token is valid.</param>
    /// <returns>True when the token is valid and describes an HTTP(S) URL.</returns>
    public bool TryReadUrlToken(string token, out string? url)
    {
        url = null;
        if (!TryUnprotect(token, out string payload) || payload.Length <= 2 || !payload.StartsWith("u|", StringComparison.Ordinal))
        {
            return false;
        }

        string candidate = payload[2..];
        if (!IsSupportedUrl(candidate, out string? validUrl))
        {
            return false;
        }

        url = validUrl;
        return true;
    }

    private static bool IsSupportedUrl(string? url, out string? validUrl)
    {
        validUrl = null;
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength)
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        validUrl = url;
        return true;
    }

    private static bool IsSafeExtension(string extension)
    {
        if (extension.Length == 0 || extension.Length > MaxExtensionLength)
        {
            return false;
        }

        foreach (char c in extension)
        {
            if (!char.IsAsciiLetterOrDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string Base64UrlEncode(byte[] data)
    {
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[]? Base64UrlDecode(string text)
    {
        string padded = text.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0:
                break;
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            default:
                return null;
        }

        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private string Protect(string payload)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(payload);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        using (AesGcm aes = new(_key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        byte[] output = new byte[NonceSize + TagSize + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, output, NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, output, NonceSize + TagSize, ciphertext.Length);
        return Base64UrlEncode(output);
    }

    private bool TryUnprotect(string token, out string payload)
    {
        payload = string.Empty;
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        byte[]? data = Base64UrlDecode(token);
        if (data is null || data.Length < NonceSize + TagSize)
        {
            return false;
        }

        byte[] plaintext = new byte[data.Length - NonceSize - TagSize];
        try
        {
            using AesGcm aes = new(_key, TagSize);
            aes.Decrypt(
                data.AsSpan(0, NonceSize),
                data.AsSpan(NonceSize + TagSize),
                data.AsSpan(NonceSize, TagSize),
                plaintext);
        }
        catch (CryptographicException)
        {
            return false;
        }

        payload = Encoding.UTF8.GetString(plaintext);
        return true;
    }

    private static void RestrictKeyPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort permission tightening.
        }
    }

    private static void WriteKeyFile(string path, byte[] key)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = path + ".tmp";
        try
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                byte[] content = Encoding.UTF8.GetBytes(Convert.ToBase64String(key));
                stream.Write(content, 0, content.Length);
                stream.Flush(true);
            }

            File.Move(temporaryPath, path, true);
            RestrictKeyPermissions(path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private byte[] LoadOrCreateKey(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                try
                {
                    byte[] existing = Convert.FromBase64String(File.ReadAllText(path).Trim());
                    if (existing.Length == KeySize)
                    {
                        RestrictKeyPermissions(path);
                        return existing;
                    }

                    _logger.LogWarning("Relay key file {Path} has an unexpected length; replacing it.", path);
                }
                catch (FormatException)
                {
                    _logger.LogWarning("Relay key file {Path} is corrupt; replacing it.", path);
                }
            }

            byte[] key = RandomNumberGenerator.GetBytes(KeySize);
            WriteKeyFile(path, key);
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to read or persist the relay token key at {Path}; using a temporary key.", path);
            return RandomNumberGenerator.GetBytes(KeySize);
        }
    }
}
