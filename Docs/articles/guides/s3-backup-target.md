# Setting Up an S3 Backup Target

`Singulink.FulcrumFS.S3` keeps the backups of a repository in a bucket of an object storage service that speaks the S3 protocol, so they are on another machine than the repository, and with a cloud service at another site. This guide covers what the service has to offer, creating the target, the credentials it needs, and how to set up the bucket.

<!-- TODO(format-v3): link the article on backups and the backup policy here, once it is written -->

## Which Services It Works With

The package is meant for AWS S3, Cloudflare R2 and SeaweedFS, which you can run yourself. Other compatible services can work as well if they have what is listed [below](#what-the-service-needs).

> [!IMPORTANT]
> The automated tests run against SeaweedFS only. AWS S3 and Cloudflare R2 document everything that the target needs, but the target has not been tested against them yet. Try your service with the [package's tests](#testing-your-own-service) before you rely on it.

## What the Service Needs

- **Conditional writes that are atomic.** A write with the header `If-None-Match: *` must fail if the object exists, and one with `If-Match` must fail if the object has changed, also when they complete a multipart upload. They are what keeps two writers from damaging one backup.
- **Objects that are durable once their write was answered.** The target counts a file as backed up when the service has answered, and the repository then destroys a deleted file that it had kept only for the backup. If the service answers before the object is safely on its disks, a power failure there can lose the only copy. AWS S3 and Cloudflare R2 document that they answer only then. **SeaweedFS does not do it by default,** and needs [a setting](#turning-on-fsync-for-seaweedfs). The target cannot find out whether a service keeps this promise.
- **Multipart uploads that can be listed and aborted.** That is how the target ends what a writer has left open that was stopped in the middle of an upload.
- **Listings that are up to date and in order.** A listing must show every object that was stored before it began, sorted by key. On AWS S3 that is a general purpose bucket, since directory buckets do not list in order.

When the target starts a new chain, which is the series of backups of one repository, it sends two writes and completes two small multipart uploads whose conditions do not hold. If the service carries any of them out, the target refuses it with a <xref:FulcrumFS.BackupTargetException> of the kind <xref:FulcrumFS.BackupTargetErrorKind.Unsupported>. That finds a service that ignores the conditions of either kind of write. It cannot show that those of a service are atomic when several writers send them at once, so check the documentation of a service that is not named above. It also lists the open uploads of the chain, with one request. A new chain has none, but a service or an access key that cannot list them is found out on the first day in this way, and not when a backup has been interrupted.

**The clock of the machine that runs the app must be right** as well. Every request is signed with the time, and a service refuses one whose time is too far off, in the same way as wrong credentials. The AWS client then takes the time from the answer and the target tries again. If that does not help, the backup fails with the kind <xref:FulcrumFS.BackupTargetErrorKind.AccessDenied> and a message that names the clock.

### Turning On fsync for SeaweedFS

SeaweedFS answers a write once it has handed the data to the operating system, which writes it to the disk some time later. Tell it to do that before it answers, for the path of your bucket. Run this in the directory of its `weed` program, with the address of your master server:

```bash
echo "fs.configure -locationPrefix=/buckets/photo-app-backups/ -fsync -apply" | ./weed shell -master=localhost:9333
```

Then check that the setting is there. The output must have an entry for `/buckets/photo-app-backups/` with `"fsync": true`:

```bash
echo "fs.configure" | ./weed shell -master=localhost:9333
```

**Do this before the first backup.** The setting only counts for what is written after it. Each write takes longer with it, since it waits for the disk.

## Creating the Target

Install the package beside `Singulink.FulcrumFS.Local`:

```text
dotnet add package Singulink.FulcrumFS.S3
```

Create the bucket first, as the target does not do that. Then create one <xref:FulcrumFS.S3BackupTarget> for it. For AWS S3, give the region of the bucket:

```csharp
using Amazon;
using FulcrumFS;

var target = new S3BackupTarget(
    bucketName: "photo-app-backups",
    keyPrefix: "fulcrumfs",
    credentials: null,   // found by the AWS client, for example in the role of the machine
    configure: config => config.RegionEndpoint = RegionEndpoint.EUCentral1);
```

For any other service, give its URL and usually an access key:

```csharp
using Amazon.Runtime;
using FulcrumFS;

var target = new S3BackupTarget(
    bucketName: "photo-app-backups",
    keyPrefix: "fulcrumfs",
    credentials: new BasicAWSCredentials(accessKey, secretKey),   // from your app's secrets
    configure: config => {
        config.ServiceURL = "https://<account-id>.r2.cloudflarestorage.com";   // R2; for SeaweedFS "http://<host>:8333", for example
        config.ForcePathStyle = true;                                          // puts the bucket in the path and not in the host name
    });
```

Then give the target an ID of your choice, in the options of the repository:

```csharp
options.UseBackupServices(BackupTargetProvider.Fixed(new Dictionary<string, BackupTarget> {
    ["offsite"] = target,
}));
```

This makes the target known to the repository. What is backed up to it, and for how long, is set by the backup policy, which names the target by its ID.

<!-- TODO(format-v3): show the policy that names the target, with the time source that it needs by default, or link the article on it -->

## Bucket and Key Prefix

Every object of the target has a key that begins with the prefix, followed by the ID of the repository and the ID of the chain: `fulcrumfs/{repository-id}/{chain-id}/...`. So several repositories can share one target, and other data can be in the same bucket under other prefixes. Pass `null` as the prefix to use the root of the bucket. Moving to another prefix later means that the target no longer finds the backups under the old one.

Leave everything under the prefix to FulcrumFS. A bucket of its own for the backups is the simplest way to do that, and keeps its credentials and rules apart from everything else.

## Credentials and Permissions

Give the target an access key or a role that can do only what it needs. On AWS S3 that is this policy, for the bucket and the prefix of the example:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": [
        "s3:ListBucket",
        "s3:ListBucketMultipartUploads"
      ],
      "Resource": "arn:aws:s3:::photo-app-backups"
    },
    {
      "Effect": "Allow",
      "Action": [
        "s3:GetObject",
        "s3:PutObject",
        "s3:DeleteObject",
        "s3:AbortMultipartUpload"
      ],
      "Resource": "arn:aws:s3:::photo-app-backups/fulcrumfs/*"
    }
  ]
}
```

`s3:ListBucket` is needed for more than listings: without it AWS S3 answers that access is denied where an object is missing, and the target cannot tell the two apart. Leave it without a condition on the prefix, which has not been tested.

`s3:ListBucketMultipartUploads` and `s3:AbortMultipartUpload` are needed when a writer goes on after another one that ended in the middle of its work. It first ends the uploads that the other has left open, since the service could otherwise complete one of them later, over a newer file. Without the right to list them the backup already fails when a chain is started, with the kind <xref:FulcrumFS.BackupTargetErrorKind.AccessDenied> and a message that names the right. That the right to abort them is missing only shows when there is an upload to end, so check that it is there.

If the bucket encrypts with a KMS key of your own, the role also needs `kms:GenerateDataKey` and `kms:Decrypt` for that key.

On Cloudflare R2, create an API token with the permission **Object Read & Write** and limit it to the bucket. On SeaweedFS, give the identity the actions `Read`, `Write` and `List` for the bucket, such as `Read:photo-app-backups`.

## Removing Abandoned Uploads

The target uploads a file of more than 8 MiB in parts. If the app stops in the middle of that, the parts stay behind. They take up space that you pay for, and an ordinary listing of the bucket does not show them. The target removes the parts of an upload that fails while the app is running. Those of an app that was stopped are removed when the next writer takes over the chain. If that never happens, for example because the target was taken out of the policy, they stay. **Set a lifecycle rule on the bucket that removes them.**

### AWS S3

Save this as `lifecycle.json`:

```json
{
  "Rules": [
    {
      "ID": "remove-abandoned-uploads",
      "Status": "Enabled",
      "Filter": { "Prefix": "fulcrumfs/" },
      "AbortIncompleteMultipartUpload": { "DaysAfterInitiation": 7 }
    }
  ]
}
```

Then apply it with an account that can configure the bucket:

```bash
aws s3api put-bucket-lifecycle-configuration --bucket photo-app-backups --lifecycle-configuration file://lifecycle.json
```

The command replaces all the lifecycle rules of the bucket, so include any that it already has.

### Cloudflare R2

There is nothing to do: a new bucket has a rule that removes such uploads after seven days. Keep that rule if you change the others.

### SeaweedFS

SeaweedFS takes the same rule with the same command, with `--endpoint-url` for the URL of your service. The rules are carried out by a worker, once a day by default. `weed mini` runs it. With `weed server`, or with the parts of SeaweedFS started one by one, run `weed admin` and `weed worker` as well, or nothing is removed.

## What Not to Set on the Bucket

- **No rule that expires objects or moves them to an archive class.** The target removes what the policy no longer needs by itself. An object that a rule removed is missing from the backup, and one in an archive class cannot be read before it has been restored.
- **No versioning without a rule that expires old versions.** In a bucket with versioning, deleting an object only hides it. So removing expired backups frees no space, and the bucket grows without limit. The next section shows what versioning is good for.
- **Never versioning on SeaweedFS.** It loses overwrites as well as deletions. SeaweedFS makes the IDs of versions from the clock of its machine, and takes the highest one as the latest. When that clock is set back, even by less than a second, as happens when it is synchronized, a write or a deletion that comes next can be older than what it replaces. SeaweedFS answers it with success, and it has no effect. On a machine whose clock was set back now and then, 13 of 1,000 overwrites and 23 of 1,000 deletions were lost in this way with SeaweedFS 4.59, and none of 2,000 without versioning. A backup whose description or list of files is an older one than was written cannot be relied on.
- **No Object Lock with a default retention on AWS S3.** It needs versioning, and no rule can remove a version before its lock has ended. The lock counts from the upload, so it ends for the oldest files first, although the backup still needs them.
- **No bucket lock on Cloudflare R2.** A bucket lock forbids overwriting, and the target overwrites some of its objects all the time.

## Protecting the Backups from the App's Own Key

Whoever takes over the machine of the app has the key of the target, and can delete the backups with it. On AWS S3 versioning protects against that:

1. Turn on versioning for the bucket, and then wait for 15 minutes before the first backup. AWS recommends that, because the change takes a while to reach all of the service, and an object that is written meanwhile can seem to be missing.
2. Add a lifecycle rule that expires versions a number of days after they were replaced or deleted (`NoncurrentVersionExpiration`). For that long, whatever was deleted or overwritten can be brought back.
3. Let the same rule remove the delete markers that have no versions left (`Expiration` with `ExpiredObjectDeleteMarker` set to `true`). Each deleted file leaves such a marker, and listings have to go past all of them.
4. Give the target's key no right to `s3:DeleteObjectVersion`, nor to change the versioning or the lifecycle rules. The policy above gives it none of these.

Storage is then freed only that many days after a backup has expired. This setup follows the documentation of AWS S3 and has not been tested yet. R2 has no versioning.

## One Writer at a Time

Only one writer at a time can work on a chain. It holds a lease, which is a small object in the chain that it renews every 20 seconds, and gives it up when it is done. If it ends without doing so, for example because the machine lost power, another writer can take the lease once it has seen it unchanged for 100 seconds. Until then it gets a <xref:FulcrumFS.BackupTargetException> of the kind <xref:FulcrumFS.BackupTargetErrorKind.LeaseHeld>, and can try again later.

A writer that cannot renew its lease stops after 40 seconds. The other 60 are for requests that it had already sent and that the service may still be working on. For the same reason a backup can pause for a minute after a request that got no answer.

**Do not pause a virtual machine while it makes backups,** for example to take a snapshot of it. A machine that was asleep sees from its clock that its lease has ended. In a virtual machine that was paused for longer than a minute the clock may not show it, and the app can go on for up to 20 seconds although another writer has the chain by then. What describes the backup is safe in that case, since those writes fail if another writer has changed the object, and nothing is deleted unless the lease was renewed within the last two seconds. The file of a [variant](file-variants.md) can be replaced with an older one.

## Testing Your Own Service

The tests of the package can run against any service. They are in the [FulcrumFS repository](https://github.com/Singulink/FulcrumFS), and take the service from the environment variable `S3_TEST_SERVICE_URL`:

```text
http://{access-key}:{secret-key}@{host}:{port}/{bucket}[?region={region}]
```

URL encode the two keys if they have characters such as `/` or `+`. Use a bucket and a key that are only for this. The bucket is created if it does not exist, and the tests delete the objects that they store in it.

For example, this starts SeaweedFS on Linux or macOS with made-up keys, in a directory where you have unpacked its `weed` program:

```bash
mkdir data
AWS_ACCESS_KEY_ID=test-access-key AWS_SECRET_ACCESS_KEY=test-secret-key \
    ./weed server -master.telemetry=false -ip=127.0.0.1 -dir=data -s3 -s3.port=8333
```

`-master.telemetry=false` keeps SeaweedFS from sending statistics to its makers. Then run the tests from the root of the repository, in another terminal:

```bash
export S3_TEST_SERVICE_URL=http://test-access-key:test-secret-key@127.0.0.1:8333/fulcrumfs-tests
dotnet test --project Tests/FulcrumFS.Tests/FulcrumFS.Tests.csproj --filter "ClassName~S3"
```

Without the variable, the tests that need a real service are skipped, and the others run against a service in memory.

## Next Steps

Here is where to go from here:

- [Backups and Database Restores](backups-and-restores.md) - Backing up a repository, and bringing it back in line after a database restore.
- [Handling Errors and Failed Commits](exception-handling.md) - Which exceptions to expect, and what to do about them.
