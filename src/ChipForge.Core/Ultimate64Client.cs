using System.Net.Http;

namespace ChipForge.Core;

/// <summary>
/// Pushes compiled .sid or .prg files to a Commodore 64 / Ultimate 64 / Ultimate II+ via its local REST API.
/// </summary>
public static class Ultimate64Client
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task PlaySidOrPrgAsync(string hostOrIp, string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp))
            throw new ArgumentException("Ultimate 64 host/IP is empty.", nameof(hostOrIp));
        if (!File.Exists(filePath))
            throw new FileNotFoundException("File not found for Ultimate 64 push.", filePath);

        string cleanHost = hostOrIp.Trim();
        if (!cleanHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !cleanHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            cleanHost = "http://" + cleanHost;
        }
        cleanHost = cleanHost.TrimEnd('/');

        bool isPrg = filePath.EndsWith(".prg", StringComparison.OrdinalIgnoreCase);
        string endpoint = isPrg ? $"{cleanHost}/v1/runners:run_prg" : $"{cleanHost}/v1/runners:sidplay";

        byte[] payload = await File.ReadAllBytesAsync(filePath, ct);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

        using var resp = await Http.PostAsync(endpoint, content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Ultimate 64 returned {(int)resp.StatusCode} ({resp.ReasonPhrase}): {body}");
        }
    }
}
