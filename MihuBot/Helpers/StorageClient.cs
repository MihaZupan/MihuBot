using MihuBot.Storage;

namespace MihuBot.Helpers;

public sealed class StorageClient
{
    private const string PathPrefix = "/s";

    private readonly HttpClient _http;
    private readonly string _containerName;
    private readonly string _containerUrl;
    private readonly StorageSasToken _sasToken;
    private readonly bool _isPublic;

    public string ContainerName => _containerName;

    public StorageClient(HttpClient httpClient, string containerName, string sasKey, bool isPublic)
    {
        _http = httpClient;
        _containerName = containerName;
        _containerUrl = $"{Constants.PublicBaseUrl}{PathPrefix}/{containerName}";
        _sasToken = new StorageSasToken(sasKey);
        _isPublic = isPublic;
    }

    public string GetFileUrl(string path, TimeSpan duration, bool writeAccess)
    {
        if (_isPublic && !writeAccess)
        {
            return $"{_containerUrl}/{path}";
        }

        string fullPath = $"{PathPrefix}/{_containerName}/{path}";
        return $"{Constants.PublicBaseUrl}{fullPath}?{CreateSasQuery(fullPath, duration, writeAccess)}";
    }

    public static string GetFileUrl(string containerSasUrl, string path)
    {
        int queryOffset = containerSasUrl.IndexOf('?');
        return $"{containerSasUrl.AsSpan(0, queryOffset)}/{path}{containerSasUrl.AsSpan(queryOffset)}";
    }

    public string GetContainerUrl(TimeSpan duration, bool writeAccess)
    {
        if (_isPublic && !writeAccess)
        {
            return _containerUrl;
        }

        return $"{_containerUrl}?{CreateSasQuery(_containerName, duration, writeAccess)}";
    }

    private string CreateSasQuery(string scope, TimeSpan duration, bool writeAccess)
    {
        DateTime expiration = DateTime.UtcNow.Add(duration);
        return $"{StorageSasToken.QueryParameterName}={_sasToken.Protect(scope, expiration, writeAccess)}";
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Head, GetFileUrl(path, TimeSpan.FromMinutes(1), writeAccess: false));
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        return response.StatusCode == HttpStatusCode.OK;
    }

    public async Task UploadAsync(string path, Stream stream, CancellationToken cancellationToken = default)
    {
        string url = GetFileUrl(path, TimeSpan.FromMinutes(1), writeAccess: true);
        using HttpResponseMessage response = await _http.PostAsync(url, new StreamContent(stream), cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
