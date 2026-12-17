using CameraController.Updater;

try
{
    using var http = new HttpClient { MaxResponseContentBufferSize = 16384, Timeout = TimeSpan.FromSeconds(30) };
    var feed = new ReleaseFeed(http, ReleaseFeed.PinnedKey());
    if (args is ["--check"])
    {
        var release = await feed.Latest();
        Console.WriteLine($"Verified stable release {release.Version} ({release.Commit})");
        return 0;
    }

    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CameraController");
    if (args is not ["--run"] || !string.Equals(Environment.ProcessPath,
        Path.Combine(root, "updates", "CameraController.Updater.exe"), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Use --check or run the installed scheduled task.");
    using var controller = new WindowsController(root);
    await new Installation(root, controller, feed, Installation.ProductVersion).Run();
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
