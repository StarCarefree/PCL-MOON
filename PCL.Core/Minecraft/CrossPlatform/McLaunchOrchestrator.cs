using PCL.Core.Minecraft.Java;
using PCL.Core.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum McLaunchStage
{
    Preparing,
    CheckingFiles,
    ExtractingNatives,
    BuildingCommand,
    Starting,
    Running,
    Exited,
    Cancelled,
    Failed
}

public sealed record McProcessLogLine(
    DateTimeOffset Timestamp,
    bool IsError,
    string Line);

public sealed record McLaunchRequest(
    McInstanceInfo Instance,
    McPlatformTarget? Target = null,
    McLauncherAccount? Account = null,
    IReadOnlyList<JavaInstallation>? AvailableJavas = null,
    string? ExplicitJavaPath = null,
    string? NativesDirectory = null,
    int? MaxMemoryMb = null,
    int? MinMemoryMb = null,
    int WindowWidth = 854,
    int WindowHeight = 480,
    IReadOnlyList<string>? ExtraJvmArguments = null,
    IReadOnlyList<string>? ExtraGameArguments = null,
    IReadOnlyDictionary<string, bool>? Features = null,
    bool ExtractNativesBeforeLaunch = true,
    bool FailOnMissingFiles = false);

public sealed record McLaunchPlan(
    McInstanceInfo Instance,
    McLaunchCommand Command,
    McNativeLibraryResolutionResult LibraryResolution,
    JavaInstallation? SelectedJava,
    IReadOnlyList<string> MissingFiles,
    string NativesDirectory);

public sealed class McLaunchSession : IDisposable
{
    private readonly Process _process;
    private readonly TaskCompletionSource<int> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    internal McLaunchSession(Process process, McLaunchCommand command)
    {
        _process = process;
        Command = command;
        Stage = McLaunchStage.Starting;
    }

    public McLaunchCommand Command { get; }
    public McLaunchStage Stage { get; private set; }
    public int? ExitCode { get; private set; }
    public int ProcessId => _process.Id;
    public Task<int> CompletionTask => _exitTcs.Task;

    public event EventHandler<McProcessLogLine>? OutputReceived;
    public event EventHandler<McLaunchStage>? StageChanged;

    internal void UpdateStage(McLaunchStage stage)
    {
        Stage = stage;
        StageChanged?.Invoke(this, stage);
    }

    internal void EmitLog(bool isError, string line)
    {
        OutputReceived?.Invoke(this, new McProcessLogLine(DateTimeOffset.Now, isError, line));
    }

    internal void CompleteExit(int exitCode)
    {
        ExitCode = exitCode;
        UpdateStage(McLaunchStage.Exited);
        _exitTcs.TrySetResult(exitCode);
    }

    internal void CompleteCancelled()
    {
        UpdateStage(McLaunchStage.Cancelled);
        _exitTcs.TrySetCanceled();
    }

    internal void CompleteFailed(Exception ex)
    {
        UpdateStage(McLaunchStage.Failed);
        _exitTcs.TrySetException(ex);
    }

    public void Kill(bool entireProcessTree = true)
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public string ExportShellScript(bool includeShebang = true, bool includeExec = true) =>
        Command.ToShellScript(includeShebang, includeExec);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _process.Dispose();
    }
}

public sealed class McLaunchOrchestrator
{
    public McLaunchPlan PrepareLaunchPlan(
        McLaunchRequest request,
        IProgress<McLaunchStage>? stageProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Instance);

        cancellationToken.ThrowIfCancellationRequested();
        stageProgress?.Report(McLaunchStage.Preparing);

        var target = request.Target ?? McPlatformTarget.Current();
        var versionsDir = Directory.GetParent(request.Instance.VersionDirectory)?.FullName
                          ?? Path.GetDirectoryName(request.Instance.VersionDirectory)!;
        var mergedJson = McInstanceCatalog.LoadMergedVersionJson(request.Instance.JsonPath, versionsDir);
        var resolution = McNativeLibraryResolver.Resolve(
            mergedJson,
            target,
            request.Instance.LibrariesDirectory,
            request.Features);

        var selectedJava = SelectSuitableJava(
            request.AvailableJavas ?? [],
            request.Instance.RequiredJavaMajorVersion,
            resolution.EffectiveTarget,
            resolution.RequiresRosetta);

        var javaExecutable = !string.IsNullOrWhiteSpace(request.ExplicitJavaPath)
            ? request.ExplicitJavaPath
            : selectedJava is not null
                ? Path.Combine(selectedJava.JavaFolder, target.IsWindows ? "javaw.exe" : "java")
                : null;

        var nativesDir = !string.IsNullOrWhiteSpace(request.NativesDirectory)
            ? request.NativesDirectory
            : Path.Combine(
                request.Instance.VersionDirectory,
                $"natives-{resolution.EffectiveTarget.OsName}-{resolution.EffectiveTarget.ArchName}");

        stageProgress?.Report(McLaunchStage.CheckingFiles);
        var missingFiles = new List<string>();
        if (!File.Exists(request.Instance.ClientJarPath))
            missingFiles.Add(request.Instance.ClientJarPath);
        foreach (var lib in resolution.Libraries)
        {
            if (!File.Exists(lib.LocalPath))
                missingFiles.Add(lib.LocalPath);
        }

        if (request.FailOnMissingFiles && missingFiles.Count > 0)
            throw new FileNotFoundException($"Missing required game files ({missingFiles.Count}).", missingFiles[0]);

        if (request.ExtractNativesBeforeLaunch && resolution.NativeLibraries.Count > 0)
        {
            stageProgress?.Report(McLaunchStage.ExtractingNatives);
            foreach (var nativeLib in resolution.NativeLibraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(nativeLib.LocalPath))
                    McVersionDownloadService.ExtractNativeArchiveSafely(
                        nativeLib.LocalPath, nativesDir, nativeLib.ExtractExcludes, cancellationToken);
            }
        }

        stageProgress?.Report(McLaunchStage.BuildingCommand);
        var classpath = new List<string>(resolution.ClasspathLibraries.Count + 1);
        foreach (var lib in resolution.ClasspathLibraries)
            classpath.Add(lib.LocalPath);
        classpath.Add(request.Instance.ClientJarPath);

        var account = request.Account;
        var options = new McLaunchCommandOptions
        {
            Target = resolution.EffectiveTarget,
            JavaExecutablePath = javaExecutable,
            MinecraftDirectory = Directory.GetParent(request.Instance.LibrariesDirectory)?.FullName
                                 ?? request.Instance.GameDirectory,
            GameDirectory = request.Instance.GameDirectory,
            WorkingDirectory = request.Instance.GameDirectory,
            NativesDirectory = nativesDir,
            LibrariesDirectory = request.Instance.LibrariesDirectory,
            AssetsDirectory = request.Instance.AssetsDirectory,
            VersionName = request.Instance.Id,
            MainClass = request.Instance.MainClass,
            ClasspathEntries = classpath,
            ExtraJvmArguments = request.ExtraJvmArguments ?? [],
            ExtraGameArguments = request.ExtraGameArguments ?? [],
            PlayerName = account?.PlayerName ?? "Player",
            Uuid = account?.Uuid ?? McAccountStore.ComputeOfflineUuid("Player"),
            AccessToken = account?.AccessToken ?? "0",
            UserType = account?.Type == McAccountType.Microsoft ? "msa" : "legacy",
            MaxMemoryMb = request.MaxMemoryMb,
            MinMemoryMb = request.MinMemoryMb,
            WindowWidth = request.WindowWidth,
            WindowHeight = request.WindowHeight
        };

        var command = McLaunchCommandBuilder.BuildFromVersionJson(mergedJson, options, request.Features);
        return new McLaunchPlan(request.Instance, command, resolution, selectedJava, missingFiles, nativesDir);
    }

    public Task<McLaunchSession> LaunchAsync(
        McLaunchRequest request,
        Action<McProcessLogLine>? onLog = null,
        IProgress<McLaunchStage>? stageProgress = null,
        CancellationToken cancellationToken = default)
    {
        var plan = PrepareLaunchPlan(request, stageProgress, cancellationToken);
        return StartProcessAsync(plan.Command, onLog, stageProgress, cancellationToken);
    }

    public Task<McLaunchSession> StartProcessAsync(
        McLaunchCommand command,
        Action<McProcessLogLine>? onLog = null,
        IProgress<McLaunchStage>? stageProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();

        var psi = command.CreateProcessStartInfo();
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        psi.CreateNoWindow = true;

        if (!string.IsNullOrWhiteSpace(psi.WorkingDirectory))
            Directory.CreateDirectory(psi.WorkingDirectory);

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        var session = new McLaunchSession(process, command);
        if (onLog is not null)
            session.OutputReceived += (_, line) => onLog(line);
        if (stageProgress is not null)
            session.StageChanged += (_, stage) => stageProgress.Report(stage);

        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) stdoutDone.TrySetResult();
            else session.EmitLog(isError: false, e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) stderrDone.TrySetResult();
            else session.EmitLog(isError: true, e.Data);
        };

        stageProgress?.Report(McLaunchStage.Starting);
        if (!process.Start())
        {
            session.Dispose();
            throw new InvalidOperationException($"Failed to start process: {psi.FileName}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        session.UpdateStage(McLaunchStage.Running);

        var registration = cancellationToken.Register(() => session.Kill(entireProcessTree: true));

        _ = Task.Run(async () =>
        {
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(stdoutDone.Task, stderrDone.Task).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                    session.CompleteCancelled();
                else
                    session.CompleteExit(process.ExitCode);
            }
            catch (Exception ex)
            {
                session.CompleteFailed(ex);
            }
            finally
            {
                registration.Dispose();
            }
        }, CancellationToken.None);

        return Task.FromResult(session);
    }

    public static JavaInstallation? SelectSuitableJava(
        IReadOnlyList<JavaInstallation> javas,
        int requiredMajorVersion,
        McPlatformTarget effectiveTarget,
        bool requiresRosetta = false)
    {
        if (javas.Count == 0)
            return null;

        var preferredMachine = requiresRosetta
            ? MachineType.AMD64
            : effectiveTarget.Arch switch
            {
                McArchType.Arm64 => MachineType.ARM64,
                McArchType.X86 => MachineType.I386,
                _ => MachineType.AMD64
            };

        return javas
            .OrderByDescending(j => j.MajorVersion == requiredMajorVersion)
            .ThenByDescending(j => j.MajorVersion >= requiredMajorVersion)
            .ThenByDescending(j => j.Architecture == preferredMachine)
            .ThenBy(j => Math.Abs(j.MajorVersion - requiredMajorVersion))
            .ThenBy(j => j.IsJre)
            .ThenByDescending(j => j.Version)
            .FirstOrDefault();
    }

    public static string ExportLaunchScript(
        McLaunchCommand command,
        string? outputPath = null,
        bool includeShebang = true,
        bool includeExec = true)
    {
        var script = command.ToShellScript(includeShebang, includeExec);
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outputPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(outputPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        return script;
    }
}
