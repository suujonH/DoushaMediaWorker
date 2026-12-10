using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Storage;

/// <summary>Uploads job outputs to an S3-compatible bucket (path-style; multipart above 64 MB).</summary>
public sealed class S3Uploader : IDisposable
{
    public const long MultipartThreshold = 64L * 1024 * 1024;
    public const long PartSize = 32L * 1024 * 1024;
    const int PartConcurrency = 4;

    readonly AmazonS3Client client;
    readonly string bucket;
    readonly bool https;

    public S3Uploader(OutputTarget target)
    {
        bucket = target.Bucket;
        var region = string.IsNullOrEmpty(target.Region) ? "us-east-1" : target.Region;
        https = target.Endpoint is null || target.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        AWSCredentials credentials = string.IsNullOrEmpty(target.SessionToken)
            ? new BasicAWSCredentials(target.AccessKeyId, target.SecretAccessKey)
            : new SessionAWSCredentials(target.AccessKeyId, target.SecretAccessKey, target.SessionToken);
        var config = new AmazonS3Config
        {
            ForcePathStyle = target.ForcePathStyle,
            // R2 / B2 / MinIO mishandle the SDK's default flexible checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            MaxErrorRetry = 5,
            Timeout = TimeSpan.FromMinutes(10),
        };
        if (string.IsNullOrEmpty(target.Endpoint))
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region);
        }
        else
        {
            config.ServiceURL = target.Endpoint;
            config.AuthenticationRegion = region;
        }

        client = new AmazonS3Client(credentials, config);
    }

    public static string ContentType(string key) => Path.GetExtension(key).ToLowerInvariant() switch
    {
        ".mp4" => key.Contains("/audio/", StringComparison.Ordinal) ? "audio/mp4" : "video/mp4",
        ".m3u8" => "application/vnd.apple.mpegurl",
        ".vtt" => "text/vtt; charset=utf-8",
        ".json" => "application/json",
        _ => "application/octet-stream",
    };

    public async Task UploadAsync(string key, string path, Action<long>? sent, CancellationToken ct)
    {
        var size = new FileInfo(path).Length;
        if (size <= MultipartThreshold)
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                FilePath = path,
                ContentType = ContentType(key),
                DisablePayloadSigning = https,
                UseChunkEncoding = false,
            }, ct).ConfigureAwait(false);
            sent?.Invoke(size);
            return;
        }

        var started = await client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = bucket, Key = key, ContentType = ContentType(key) }, ct).ConfigureAwait(false);
        try
        {
            var count = (int)((size + PartSize - 1) / PartSize);
            var etags = new PartETag[count];
            long done = 0;
            var next = 0;
            async Task WorkerAsync()
            {
                var buffer = new byte[PartSize];
                while (true)
                {
                    var index = Interlocked.Increment(ref next) - 1;
                    if (index >= count) return;
                    var offset = index * PartSize;
                    var length = (int)Math.Min(PartSize, size - offset);
                    await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
                    {
                        file.Seek(offset, SeekOrigin.Begin);
                        await file.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                    }

                    using var body = new MemoryStream(buffer, 0, length, false);
                    var response = await client.UploadPartAsync(new UploadPartRequest
                    {
                        BucketName = bucket,
                        Key = key,
                        UploadId = started.UploadId,
                        PartNumber = index + 1,
                        PartSize = length,
                        InputStream = body,
                        DisablePayloadSigning = https,
                        UseChunkEncoding = false,
                    }, ct).ConfigureAwait(false);
                    etags[index] = new PartETag(index + 1, response.ETag);
                    sent?.Invoke(Interlocked.Add(ref done, length));
                }
            }

            await Task.WhenAll(Enumerable.Range(0, Math.Min(PartConcurrency, count)).Select(_ => Task.Run(WorkerAsync, ct))).ConfigureAwait(false);
            await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = started.UploadId,
                PartETags = [.. etags],
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = started.UploadId },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (AmazonServiceException)
            {
            }

            throw;
        }
    }

    public void Dispose() => client.Dispose();
}
