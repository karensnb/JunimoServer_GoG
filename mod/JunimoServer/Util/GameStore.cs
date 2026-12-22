using System;

namespace JunimoServer.Util;

// Game version the server runs.
public enum GameStore
{
    Steam,
    Gog,
}

// Reads GAME_STORE.
public static class GameStoreSetting
{
    public const string EnvVar = "GAME_STORE";

    // Version this mod was built for.
    public const GameStore Built =
#if GOG_BUILD
    GameStore.Gog;
#else
    GameStore.Steam;
#endif

    // Returns an error message if GAME_STORE does not match this build, or null if it does.
    public static string? DescribeMismatch(string? value, GameStore built = Built)
    {
        GameStore requested;
        try
        {
            requested = Parse(value);
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }

        if (requested == built)
        {
            return null;
        }
        var builtName = built.ToString().ToLowerInvariant();
        return $"This server was built for the {builtName} version of the game, but {EnvVar} is "
            + $"\"{value}\" (unset means \"steam\"). Set {EnvVar}={builtName}, or rebuild the image with "
            + $"the build argument {EnvVar}={requested.ToString().ToLowerInvariant()}.";
    }

    // Empty means steam. Any other unknown value is an error.
    public static GameStore Parse(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "steam" => GameStore.Steam,
            "gog" => GameStore.Gog,
            _ => throw new ArgumentException(
                $"{EnvVar} must be \"steam\" or \"gog\", got \"{value}\"."
            ),
        };
}
