using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class OriginsBatwingTravel : Script
{
    private const int CheckMs = 500;
    private const int ArrivalGraceMs = 4000;
    private long _nextCheck;
    private long _readySince;
    private nint _readyWorld;
    private bool _stopRequested;
    private bool _functionsUnavailable;

    public override void OnEnterMenu() => ResetArrival();

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (_functionsUnavailable || now < _nextCheck)
            return;
        _nextCheck = now + CheckMs;

        try
        {
            CheckArrival(now);
        }
        catch (InvalidOperationException)
        {
            ResetArrival();
        }
        catch (Exception error)
        {
            _functionsUnavailable = true;
            Debug.LogToHost($"Origins Batwing: arrival check disabled for this session ({error.GetType().Name}: {error.Message}).");
        }
    }

    private void CheckArrival(long now)
    {
        var primary = Game.GetEngine().GamePlayers.FirstOrDefault(player => player.ControllerId == 0)?.Actor
            as RPlayerController;
        if (primary is not { IsValid: true, bCinematicMode: true }
            || primary.WorldInfo is not { NetMode: WorldInfo.ENetMode.NM_Standalone, Game: RGameInfo game } world
            || game.GameMode != RGameInfo.EGameModes.EGM_Story
            || SplitScreen.GetLivePawnActor(primary) is null
            || primary.ActiveCinematicMode is not null
            || game.BatwingTransitionHandler is not { IsValid: true, bLoading: false, BatwingTransition: null })
        {
            ResetArrival();
            return;
        }

        using var mapName = world.GetMapName();
        var destination = mapName.ToString();
        if (!string.Equals(destination, "BatCaveHQ", StringComparison.OrdinalIgnoreCase))
        {
            ResetArrival();
            return;
        }

        var playing = Game.IsFullscreenMoviePlaying(primary);
        if (_stopRequested && _readyWorld == world.Ptr)
        {
            if (!playing)
            {
                primary.DisableCinematicMode();
                ResetArrival();
                Debug.LogToHost("Origins Batwing: flight movie stopped and Batman's controls restored.");
            }
            return;
        }

        if (!playing || !world.StreamingLevels.Any(level => level is { bIsVisible: true, LoadedLevel: not null }
                && level.PackageName.ToString().Equals(destination, StringComparison.OrdinalIgnoreCase))
            || world.StreamingLevels.Any(level => level is { bShouldBeVisible: true, bIsVisible: false }))
        {
            ResetArrival();
            return;
        }

        var movie = Path.GetFileNameWithoutExtension(Game.GetLastFullscreenMovieName());
        if (!string.Equals(movie, "EpX_Batwing_FastTravel", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(movie, "FastTravel_10sCD", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(movie, "FastTravel_20sCD", StringComparison.OrdinalIgnoreCase))
        {
            ResetArrival();
            return;
        }

        if (_readyWorld != world.Ptr)
        {
            _readyWorld = world.Ptr;
            _readySince = now;
            Debug.LogToHost($"Origins Batwing: {destination} is loaded but flight movie '{movie}' is still playing.");
        }
        if (now - _readySince < ArrivalGraceMs)
            return;

        _stopRequested = true;
        Debug.LogToHost($"Origins Batwing: ending the completed flight to {destination}.");
        Game.StopFullscreenMovie();
    }

    private void ResetArrival()
    {
        _readyWorld = 0;
        _readySince = 0;
        _stopRequested = false;
    }
}
