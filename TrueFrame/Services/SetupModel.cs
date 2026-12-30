namespace TrueFrame.Services;

public enum SetupGenre { CompetitiveShooter, Moba, Other }

public enum SetupPreset { Balanced, Competitive }

/// <summary>What the app already knows before asking. LaptopDetected is null when detection failed.</summary>
public sealed record SetupContext(bool? LaptopDetected, bool IsElevated, bool AntiCheatDetected);

/// <summary>Answers of the first-run setup. Pure data and rules: applies no tweak and changes no Windows state.</summary>
public sealed record SetupAnswers(bool Laptop, bool AntiCheatSafeMode, SetupGenre Genre, bool SimpleMode)
{
    /// <summary>Starting answers. Safe mode is on, and an unknown chassis is treated as a laptop.</summary>
    public static SetupAnswers Defaults(SetupContext context, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        var genre = Enum.TryParse<SetupGenre>(settings.SetupGenre, out var saved) && Enum.IsDefined(saved)
            ? saved
            : SetupGenre.Other;
        return new SetupAnswers(
            settings.SetupLaptop ?? context.LaptopDetected ?? true,
            context.AntiCheatDetected || settings.AntiCheatSafeMode,
            genre,
            settings.SimpleMode);
    }

    /// <summary>A detected anti-cheat always keeps safe mode on, whatever was answered.</summary>
    public SetupAnswers Enforce(SetupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.AntiCheatDetected ? this with { AntiCheatSafeMode = true } : this;
    }

    /// <summary>A suggestion only. Competitive is offered to desktop players of competitive genres.</summary>
    public SetupPreset Suggest() =>
        !Laptop && Genre is SetupGenre.CompetitiveShooter or SetupGenre.Moba
            ? SetupPreset.Competitive
            : SetupPreset.Balanced;

    /// <summary>The settings to save when the person finishes the setup.</summary>
    public AppSettings ApplyTo(AppSettings settings, SetupContext context)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var answers = Enforce(context);
        return settings with
        {
            SetupCompleted = true,
            SetupLaptop = answers.Laptop,
            SetupGenre = answers.Genre.ToString(),
            AntiCheatSafeMode = answers.AntiCheatSafeMode,
            SimpleMode = answers.SimpleMode,
        };
    }

    /// <summary>Skipping only stops the setup from showing again; every preference stays as it was.</summary>
    public static AppSettings Skip(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with { SetupCompleted = true };
    }
}
