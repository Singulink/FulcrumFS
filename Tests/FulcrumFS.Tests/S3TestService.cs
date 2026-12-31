using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Util;

namespace FulcrumFS;

// The real S3-style service that the tests run against, which the environment variable S3_TEST_SERVICE_URL names:
//
//   http://{access key}:{secret key}@{host}:{port}/{bucket}[?region={region}]
//
// The keys are URL encoded. The bucket is created if it is not there. Without the variable the tests that need a service are inconclusive.
internal sealed class S3TestService
{
    public const string VariableName = "S3_TEST_SERVICE_URL";

    private static readonly Lazy<Task<S3TestService?>> _instance = new(CreateAsync);

    private readonly string _serviceUrl;
    private readonly string? _region;

    private S3TestService(Uri uri)
    {
        string[] keys = uri.UserInfo.Split(':');

        if (keys.Length is not 2 || uri.AbsolutePath.Length < 2)
            throw new FormatException($"{VariableName} must have the form http://accessKey:secretKey@host:port/bucket.");

        _serviceUrl = uri.GetLeftPart(UriPartial.Authority).Replace(uri.UserInfo + "@", string.Empty, StringComparison.Ordinal);
        _region = uri.Query.StartsWith("?region=", StringComparison.Ordinal) ? uri.Query["?region=".Length..] : null;
        BucketName = uri.AbsolutePath.Trim('/');
        Credentials = new BasicAWSCredentials(Uri.UnescapeDataString(keys[0]), Uri.UnescapeDataString(keys[1]));
    }

    public string BucketName { get; }

    public AWSCredentials Credentials { get; }

    public static async Task<S3TestService> GetAsync()
    {
        return await _instance.Value ?? throw new AssertInconclusiveException($"{VariableName} names no S3-style service to test against.");
    }

    public void Configure(AmazonS3Config config)
    {
        config.ServiceURL = _serviceUrl;
        config.ForcePathStyle = true;

        if (_region is not null)
            config.AuthenticationRegion = _region;
    }

    private static async Task<S3TestService?> CreateAsync()
    {
        string? url = Environment.GetEnvironmentVariable(VariableName);

        if (string.IsNullOrWhiteSpace(url))
            return null;

        var service = new S3TestService(new Uri(url));
        var config = new AmazonS3Config();
        service.Configure(config);
        using var client = new AmazonS3Client(service.Credentials, config);

        if (!await AmazonS3Util.DoesS3BucketExistV2Async(client, service.BucketName))
            await client.PutBucketAsync(service.BucketName);

        return service;
    }
}
