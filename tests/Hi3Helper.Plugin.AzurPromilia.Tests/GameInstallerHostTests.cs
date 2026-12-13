using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hi3Helper.Plugin.AzurPromilia;
using Hi3Helper.Plugin.AzurPromilia.GameData;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;

internal static class GameInstallerHostTests
{
    private const string Executable = "AzurPromilia.exe";

    internal static async Task RunAsync()
    {
        byte[] initialFile = Encoding.UTF8.GetBytes("version one fixture");
        byte[] updatedFile = Encoding.UTF8.GetBytes("version two fixture");
        GameInstallPlan current = CreatePlan("1.0.0.30", initialFile);
        int plansRequested = 0;
        bool failVersionCheck = false;
        var region = AzurPromiliaRegion.China with
        {
            LoadGameVersion = (_, _, _) => failVersionCheck
                ? Task.FromException<Version?>(new HttpRequestException("Version fixture is unavailable."))
                : Task.FromResult<Version?>(current.Version),
            LoadGameInstallPlan = (_, _, _) =>
            {
                Interlocked.Increment(ref plansRequested);
                return Task.FromResult(current);
            }
        };

        var manager = new OfficialLauncherManager(region);
        var installer = new OfficialLauncherInstaller(manager, new FixtureHandler(initialFile, updatedFile));
        DirectoryInfo folder = Directory.CreateTempSubdirectory("AzurPromilia-HostInstall-");
        var states = new List<InstallProgressState>();
        try
        {
            await CheckProcessObservationAsync(folder.FullName);
            Guid request = Guid.CreateVersion7();
            manager.InitAsync(in request, out nint initialized);
            Require(await initialized.AsTask<int>().WaitAsync(TimeSpan.FromSeconds(15)) == 0, "Game manager initialization failed.");
            manager.SetGamePath(folder.FullName);
            manager.GetApiGameVersion(out GameVersion offered);
            Require(offered == new GameVersion("1.0.0.30") && plansRequested == 0,
                "Collapse must receive version metadata during initialization without loading a file index.");
            manager.IsGameInstalled(out bool alreadyInstalled);
            Require(!alreadyInstalled, "An empty directory must not appear installed.");

            request = Guid.CreateVersion7();
            installer.GetGameSizeAsync(GameInstallerKind.Install, in request, out nint total);
            Require(await total.AsTask<long>().WaitAsync(TimeSpan.FromSeconds(15)) == initialFile.Length,
                "Collapse must receive the actual installation size.");

            request = Guid.CreateVersion7();
            installer.GetGameDownloadedSizeAsync(GameInstallerKind.Install, in request, out nint downloaded);
            Require(await downloaded.AsTask<long>().WaitAsync(TimeSpan.FromSeconds(15)) == 0,
                "A new installation must have no previously downloaded files.");

            long transferred = 0;
            request = Guid.CreateVersion7();
            installer.StartInstallAsync((in InstallProgress progress) => transferred = progress.DownloadedBytes,
                states.Add, in request, out nint installation);
            await installation.AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            manager.IsGameInstalled(out alreadyInstalled);
            Require(alreadyInstalled && transferred == initialFile.Length && states[^1] == InstallProgressState.Completed &&
                    plansRequested == 1,
                "Sizing and installation must reuse a single verified file index.");

            await ChinaGameReleaseSourceTests.CheckColdImportedUpdateAsync(folder.FullName);

            manager.SetCurrentGameVersion(new GameVersion("9.0.0.0"));
            manager.GetCurrentGameVersion(out GameVersion installedVersion);
            Require(installedVersion == new GameVersion("1.0.0.30"), "Host calls cannot set a version that is absent on disk.");

            current = CreatePlan("1.0.0.31", updatedFile);
            request = Guid.CreateVersion7();
            manager.InitAsync(in request, out initialized);
            await initialized.AsTask<int>().WaitAsync(TimeSpan.FromSeconds(15));
            manager.IsGameHasUpdate(out bool hasUpdate);
            Require(hasUpdate && plansRequested == 1, "Version metadata alone should surface the Update action.");

            request = Guid.CreateVersion7();
            installer.StartUpdateAsync(null, states.Add, in request, out nint update);
            await update.AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            manager.GetCurrentGameVersion(out installedVersion);
            manager.IsGameHasUpdate(out hasUpdate);
            Require(installedVersion == new GameVersion("1.0.0.31") && !hasUpdate && plansRequested == 2 &&
                File.ReadAllBytes(Path.Combine(folder.FullName, Executable)).SequenceEqual(updatedFile),
                "An update started without sizing must load and commit a fresh verified file index.");

            failVersionCheck = true;
            request = Guid.CreateVersion7();
            manager.InitAsync(in request, out initialized);
            Require(await initialized.AsTask<int>().WaitAsync(TimeSpan.FromSeconds(15)) == 0,
                "A failed version query must allow the game page to initialize.");
            manager.IsGameInstalled(out alreadyInstalled);
            Require(alreadyInstalled && plansRequested == 2, "A failed version check must retain local installation state.");

            failVersionCheck = false;
            current = CreatePlan("1.0.0.30", initialFile);
            request = Guid.CreateVersion7();
            manager.InitAsync(in request, out initialized);
            await initialized.AsTask<int>().WaitAsync(TimeSpan.FromSeconds(15));
            manager.IsGameHasUpdate(out hasUpdate);
            Require(!hasUpdate, "An older verified version must not surface the Update action.");
        }
        finally
        {
            installer.Dispose();
            manager.Dispose();
            folder.Delete(recursive: true);
        }
    }

    private static async Task CheckProcessObservationAsync(string otherDirectory)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test process path.");
        using InstalledGameProcess? current = InstalledGameProcess.Find(executable);
        ArgumentNullException.ThrowIfNull(current);
        Require(current.Started > DateTime.MinValue && current.Started <= DateTime.Now,
            "A running executable must report its process start time.");

        using InstalledGameProcess? sameName = InstalledGameProcess.Find(Path.Combine(otherDirectory, Path.GetFileName(executable)));
        Require(sameName is null, "The same filename in a different directory must not count as a running game.");

        using var cancellation = new CancellationTokenSource();
        Task waiting = current.WaitForExitAsync(cancellation.Token);
        Require(!waiting.IsCompleted, "Waiting must continue while the observed process is running.");
        cancellation.Cancel();
        try
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Cancelling the wait must release it without stopping the process.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static GameInstallPlan CreatePlan(string version, byte[] payload)
    {
        return new("AzurPromiliaCN", Version.Parse(version), Convert.ToHexStringLower(SHA256.HashData(payload)),
            new Uri("https://example.invalid/content/"),
            [new GameFile(payload.Length, Convert.ToHexStringLower(MD5.HashData(payload)), Executable, version + "/game.exe")], []);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FixtureHandler(byte[] initialFile, byte[] updatedFile) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            byte[] payload = request.RequestUri?.AbsolutePath switch
            {
                "/content/1.0.0.30/game.exe" => initialFile,
                "/content/1.0.0.31/game.exe" => updatedFile,
                _ => throw new InvalidOperationException("The installer requested a file outside the verified release.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }

}
