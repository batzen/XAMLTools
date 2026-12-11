using Cake.Common;
using Cake.Common.Build;
using Cake.Common.Diagnostics;
using Cake.Common.IO;
using Cake.Common.Tools.DotNet;
using Cake.Common.Tools.DotNet.Build;
using Cake.Common.Tools.DotNet.MSBuild;
using Cake.Common.Tools.DotNet.Pack;
using Cake.Common.Tools.DotNet.Test;
using Cake.Common.Tools.GitVersion;
using Cake.Core;
using Cake.Core.IO;
using Cake.Frosting;

public static class Program
{
    public static int Main(string[] args)
    {
        // CI systems (e.g. AppVeyor) read the build output as UTF-8.
        // Without this, the output is written using the console code page, which scrambles non-ASCII characters (e.g. the task summary table).
        // On Windows this also switches the console code page, so child processes sharing the console write UTF-8, too.
        Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // Equivalent of Nuke's [UnsetVisualStudioEnvironmentVariables]: don't let a VS-hosted MSBuild leak into the build.
        foreach (var variable in new[] { "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
        {
            Environment.SetEnvironmentVariable(variable, null);
        }

        return new CakeHost()
               .UseContext<BuildContext>()
               .UseLifetime<BuildLifetime>()
               .UseWorkingDirectory(FindRootDirectory())
               .InstallTool(new Uri("dotnet:?package=GitVersion.Tool&version=6.5.1"))
               .Run(NormalizeArguments(args));
    }

    // Keeps the Nuke style positional target ("build.cmd CI") working by mapping it to "--target=CI".
    private static IEnumerable<string> NormalizeArguments(string[] args)
    {
        if (args.Length > 0
            && args[0].StartsWith('-') == false)
        {
            return new[] { $"--target={args[0]}" }.Concat(args.Skip(1));
        }

        return args;
    }

    private static string FindRootDirectory()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(System.IO.Path.Combine(directory.FullName, "XAMLTools.sln")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not find the repository root (XAMLTools.sln).");
    }
}

public class BuildContext : FrostingContext
{
    public BuildContext(ICakeContext context)
        : base(context)
    {
        IsLocalBuild = context.BuildSystem().IsLocalBuild;
        BuildConfiguration = context.Argument("configuration", IsLocalBuild ? "Debug" : "Release");

        RootDirectory = context.Environment.WorkingDirectory;
        Solution = RootDirectory.CombineWithFilePath("XAMLTools.sln");
        SourceDirectory = RootDirectory.Combine("src");
        BuildBinDirectory = RootDirectory.Combine("bin");
        TestResultsDirectory = RootDirectory.Combine("TestResults");
        ArtifactsDirectory = context.Argument("artifacts-directory", RootDirectory.Combine("artifacts").FullPath);
    }

    public bool IsLocalBuild { get; }

    public string BuildConfiguration { get; }

    public DirectoryPath RootDirectory { get; }

    public FilePath Solution { get; }

    public DirectoryPath SourceDirectory { get; }

    public DirectoryPath BuildBinDirectory { get; }

    public DirectoryPath TestResultsDirectory { get; }

    public DirectoryPath ArtifactsDirectory { get; }

    public GitVersion? GitVersion { get; set; }

    public string InformationalVersion => GitVersion?.InformationalVersion ?? "1.0.0";

    public string SemVer => GitVersion?.SemVer ?? "1.0.0";

    public string FullSemVer => GitVersion?.FullSemVer ?? "1.0.0";

    public string AssemblySemVer => GitVersion?.AssemblySemVer ?? "1.0.0";

    public string AssemblySemFileVer => GitVersion?.AssemblySemFileVer ?? "1.0.0";

    public string MajorMinorPatch => GitVersion?.MajorMinorPatch ?? "1.0.0";

    public DotNetMSBuildSettings CreateBuildMSBuildSettings()
    {
        return new DotNetMSBuildSettings()
               .SetAssemblyVersion(AssemblySemVer)
               .SetFileVersion(AssemblySemVer)
               .SetInformationalVersion(InformationalVersion);
    }

    public DotNetMSBuildSettings CreatePackMSBuildSettings()
    {
        var settings = new DotNetMSBuildSettings()
                       .SetVersion(FullSemVer)
                       .SetAssemblyVersion(AssemblySemVer)
                       .SetFileVersion(AssemblySemFileVer)
                       .SetInformationalVersion(InformationalVersion);

        if (GitVersion is not null)
        {
            settings.WithProperty("RepositoryBranch", GitVersion.BranchName)
                    .WithProperty("RepositoryCommit", GitVersion.Sha);
        }

        return settings;
    }
}

public sealed class BuildLifetime : FrostingLifetime<BuildContext>
{
    public override void Setup(BuildContext context, ISetupContext info)
    {
        try
        {
            context.GitVersion = context.GitVersion(new GitVersionSettings { NoFetch = true });
        }
        catch (Exception exception)
        {
            if (context.IsLocalBuild == false)
            {
                throw new Exception("Could not initialize GitVersion.", exception);
            }

            context.Warning("Could not initialize GitVersion: {0}", exception.Message);
        }

        context.Information("IsLocalBuild      : {0}", context.IsLocalBuild);
        context.Information("Configuration     : {0}", context.BuildConfiguration);

        context.Information("Informational     : {0}", context.InformationalVersion);
        context.Information("SemVer            : {0}", context.SemVer);
        context.Information("FullSemVer        : {0}", context.FullSemVer);
        context.Information("AssemblySemVer    : {0}", context.AssemblySemVer);
        context.Information("AssemblySemFileVer: {0}", context.AssemblySemFileVer);
        context.Information("MajorMinorPatch   : {0}", context.MajorMinorPatch);
    }

    public override void Teardown(BuildContext context, ITeardownContext info)
    {
    }
}

[TaskName("Compile")]
public sealed class CompileTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            context.DotNetBuild(context.Solution.FullPath, new DotNetBuildSettings
            {
                Configuration = configuration,
                MSBuildSettings = context.CreateBuildMSBuildSettings(),
            });
        }
    }
}

// Like the Nuke build, Test does not depend on Compile (it runs with --no-build), it only runs after it when both are requested.
[TaskName("Test")]
public sealed class TestTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        context.CleanDirectory(context.TestResultsDirectory);

        var testProjectDirectory = context.SourceDirectory.Combine("tests").Combine("XAMLTools.Tests");

        context.DotNetTest(testProjectDirectory.FullPath, new DotNetTestSettings
        {
            Configuration = context.BuildConfiguration,
            WorkingDirectory = testProjectDirectory,
            NoBuild = true,
            NoRestore = true,
            Loggers = new[] { "trx" },
            ResultsDirectory = context.TestResultsDirectory,
            Verbosity = DotNetVerbosity.Normal,
        });
    }
}

[TaskName("Pack")]
[IsDependentOn(typeof(CompileTask))]
public sealed class PackTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        context.CleanDirectory(context.ArtifactsDirectory);

        Pack(context, "XAMLTools.MSBuild");

        context.Zip(context.BuildBinDirectory.Combine(context.BuildConfiguration).Combine("XAMLTools"),
                    context.ArtifactsDirectory.CombineWithFilePath($"XAMLTools-v{context.FullSemVer}.zip"));

        Pack(context, "XAMLTools");
    }

    private static void Pack(BuildContext context, string projectName)
    {
        context.DotNetPack(context.SourceDirectory.Combine(projectName).FullPath, new DotNetPackSettings
        {
            Configuration = context.BuildConfiguration,
            MSBuildSettings = context.CreatePackMSBuildSettings(),
        });
    }
}

// ReSharper disable once InconsistentNaming
[TaskName("CI")]
[IsDependentOn(typeof(CompileTask))]
[IsDependentOn(typeof(TestTask))]
[IsDependentOn(typeof(PackTask))]
public sealed class CITask : FrostingTask<BuildContext>
{
}

[TaskName("Default")]
[IsDependentOn(typeof(CompileTask))]
public sealed class DefaultTask : FrostingTask<BuildContext>
{
}
