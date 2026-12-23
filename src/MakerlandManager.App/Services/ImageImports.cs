using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Images;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.App.Services;

/// <summary>Copies images to libraries, each copy a job. UI thread only.</summary>
public sealed class ImageImports(IImageImporter importer, IPlacementSource placement, JobRunner jobs)
{
    public Task<bool> StartAsync(string file, ImageLibrary library) =>
        jobs.Start($"Import {Path.GetFileName(file)}", library.Name, "connecting", async (progress, cancellationToken) =>
        {
            var host = await placement.FindReaderAsync(library, cancellationToken);
            var copying = new UiProgress<ImportProgress>(p =>
                progress.Report(new JobProgress($"copying · {Gigabytes(p.SentBytes)} of {Gigabytes(p.TotalBytes)} GB", p.Percent)));
            await importer.ImportAsync(file, library, host, copying, cancellationToken);
            return "imported";
        }, canStop: true);

    private static string Gigabytes(long bytes) => (bytes / (double)(1L << 30)).ToString("0.0");
}
