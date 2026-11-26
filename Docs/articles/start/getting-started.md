<div class="article">

# Getting Started

This page installs FulcrumFS in an ASP.NET Core app, creates a repository, stores an uploaded photo together with the database row that references it, and serves the photo back.

### Installing

Install the local repository and the image processing package:

```text
dotnet add package Singulink.FulcrumFS.Local
dotnet add package Singulink.FulcrumFS.Images
```

`Singulink.FulcrumFS.Local` brings in `Singulink.FulcrumFS` and `Singulink.FulcrumFS.Core` with it. [What FulcrumFS Does](what-it-does.md#packages) lists the other packages. The library needs .NET 10.0 or later.

> [!IMPORTANT]
> Keep the repository on a local file system. Network file systems, such as NFS mounts and SMB shares, are not supported (see [Where to Put the Repository](../guides/configuring-a-repository.md#where-to-put-the-repository)).

## Creating a Repository

<!-- TODO(format-v3): v3 requires Version3 or Latest and a removal rule for deleted files; update the registration -->

Register the repository as a singleton, and open it once at startup with <xref:FulcrumFS.FileRepo.EnsureCreated*>. That one call creates the repository if it does not exist yet, and opens it:

```csharp
using FulcrumFS;
using FulcrumFS.Images;
using Microsoft.EntityFrameworkCore;
using Singulink.IO;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddFileRepo(options => {
    options.BaseDirectory = DirectoryPath.ParseAbsolute(@"C:\AppData\PhotoApp\Files");   // the repository's directory
    options.MinimumFormatVersion = RepoFormatVersion.Version2;                           // the format for a new application
});

var app = builder.Build();
app.Services.GetRequiredService<FileRepo>().EnsureCreated();   // creates the repository if needed and opens it
```

The repository uses the path types of Singulink.IO.FileSystem, such as <xref:Singulink.IO.IAbsoluteDirectoryPath>, which is why `using Singulink.IO;` sits next to `using FulcrumFS;`. [Configuring a Repository](../guides/configuring-a-repository.md) covers the other options, configuration files and the format version.

## Storing an Upload

<!-- TODO(format-v3): in v3 the database commit is passed to CommitAsync (or the transaction is staged first); update the example -->

A file is added inside a repository transaction, through a processing pipeline that checks it. Its <xref:FulcrumFS.FileId> goes on the database row that owns it. Then the database commits first, and the repository second:

```csharp
// Accepts JPEG and PNG photos of up to 40 megapixels. The processor decodes each upload,
// so a file that is not really an image is rejected.
var photoPipeline = new ImageProcessor(new ImageProcessingOptions {
    Formats = [new ImageFormatMapping(ImageFormat.Jpeg), new ImageFormatMapping(ImageFormat.Png)],
    SourceValidation = new ImageSourceValidationOptions { MaxPixels = 40_000_000 },
});

app.MapPost("/api/photos", async (IFormFile upload, FileRepo repo, PhotoDbContext db) => {
    await using var source = upload.OpenReadStream();
    await using var txn = await repo.BeginTransactionAsync();

    RepoFileGroupInfo added;

    try
    {
        added = await txn.AddAsync(source, Path.GetExtension(upload.FileName), leaveOpen: true, photoPipeline);
    }
    catch (FileProcessingException ex)
    {
        return Results.BadRequest(ex.Message);   // rejected: a failed add stores nothing
    }

    var photo = new Photo { Name = upload.FileName, FileId = added.FileId };   // the row references the file
    db.Photos.Add(photo);

    await db.SaveChangesAsync();   // 1. Database first.
    await txn.CommitAsync();       // 2. Repository second.

    return Results.Ok(photo.Id);
}).DisableAntiforgery();   // this sample API takes no antiforgery token
```

If the process crashes between the two commits, the row still finds its file. If the request fails before the repository commit, disposing the transaction leaves the file for a later cleanup pass, which keeps it if a row references it and deletes it if not. [Committing Safely](committing-safely.md) explains both rules, and the one thing this needs from you: a scheduled cleanup pass.

#### Database types

The example uses Entity Framework Core, but any database works the same way. These are its types, registered with `AddDbContext<PhotoDbContext>`:

```csharp
public sealed class Photo
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required Guid FileId { get; set; }   // a FileId converts to a Guid implicitly
}

public sealed class PhotoDbContext(DbContextOptions<PhotoDbContext> options) : DbContext(options)
{
    public DbSet<Photo> Photos => Set<Photo>();
}
```

## Serving the Photo

Fetch the file by its <xref:FulcrumFS.FileId> with <xref:FulcrumFS.FileRepo.GetAsync*>, and open it with <xref:FulcrumFS.RepoFileInfo.Open*>:

```csharp
app.MapGet("/api/photos/{id}", async (int id, FileRepo repo, PhotoDbContext db) => {
    var photo = await db.Photos.FindAsync(id);

    if (photo is null)
        return Results.NotFound();

    var info = await repo.GetAsync((FileId)photo.FileId);    // the main file of the group
    string contentType = info.Extension is ".png" ? "image/png" : "image/jpeg";

    return Results.File(info.Open(FileAccessPattern.Sequential), contentType, photo.Name);   // read from start to end
});

app.Run();
```

> [!WARNING]
> Always open a file through <xref:FulcrumFS.RepoFileInfo.Open*> or <xref:FulcrumFS.FileRepo.OpenAsync*>, never through <xref:FulcrumFS.RepoFileInfo.Path>. The repository relies on the sharing options of its streams to coordinate cleanup with readers (see [Fetching Files](../guides/fetching-files.md)).

## Next Steps

Here is where to go from here:

- [Committing Safely](committing-safely.md) - The three rules that keep files and rows in step.
- [Before You Go Live](before-going-live.md) - What to check before a repository goes into production.
- [Processing Pipelines](../guides/processing-pipelines.md) - Validating uploads, thumbnails and other processing.
- [Configuring a Repository](../guides/configuring-a-repository.md) - The options, configuration files and the format version.

</div>
