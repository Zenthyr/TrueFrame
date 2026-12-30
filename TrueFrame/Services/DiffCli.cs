using System.IO;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>
/// --diff file.trueframe [--portable]. Read-only, so it runs beside an open TrueFrame and without WPF.
/// Exit code: 0 everything matches, 1 something differs or was not checked, 2 the comparison failed.
/// </summary>
public static class DiffCli
{
    private const string Switch = "--diff";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);

    public static bool IsRequested(string[] args) =>
        args.Contains(Switch, StringComparer.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        // Fails harmlessly when there is no parent console; redirected output still works.
        AttachConsole(-1);
        try
        {
            int index = Array.FindIndex(args, a => a.Equals(Switch, StringComparison.OrdinalIgnoreCase));
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Usage: TrueFrame.exe --diff <file.trueframe> [--portable]");
                return 2;
            }
            var info = new FileInfo(args[index + 1]);
            if (!info.Exists) throw new FileNotFoundException("File not found: " + info.FullName);
            if (info.Length > TrueFrameFile.MaxBytes) throw new InvalidDataException("The file is too large.");
            var file = TrueFrameFile.Read(File.ReadAllText(info.FullName));

            var privileges = new PrivilegeService();
            var backup = new RegistryBackupService(privileges);
            var engine = new TweakEngineService(backup, new RestorePointService(),
                new AntiCheatGuardService(), privileges);
            var catalog = engine.Tweaks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var applied = catalog.Where(engine.HasSnapshot).ToList();

            TweakState StateOf(string id)
            {
                try { return engine.GetState(id); }
                catch (Exception ex) // one unreadable tweak must not end the whole comparison
                {
                    Console.Error.WriteLine($"{ProfileDiff.Clean(id)}: {ex.Message}");
                    return TweakState.Locked;
                }
            }

            IReadOnlyList<Models.GameProfile>? local = null;
            if (privileges.CanWritePerUser)
            {
                var loaded = new ProfileStoreService(backup.UserStoreDirectory, privileges).Load();
                foreach (var error in loaded.Errors) Console.Error.WriteLine(ProfileDiff.Clean(error));
                local = loaded.Profiles;
            }

            var result = ProfileDiff.Compare(file, catalog, applied, StateOf, local);
            Console.WriteLine(result.Report);
            if (!privileges.IsElevated)
                Console.WriteLine("Standard User: machine-wide tweaks may be missing from this comparison.");
            return result.Differences + result.Unknown == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            // Top of a command-line run: report every failure as exit code 2 instead of a crash dialog.
            Console.Error.WriteLine("Diff failed: " + ProfileDiff.Clean(ex.Message));
            return 2;
        }
    }
}
