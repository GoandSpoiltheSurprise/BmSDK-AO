using BmSDK;

namespace Etkramer.SplitScreen.Rendering;

// The RockOn split-screen router is installed natively by BmSDK.Host before
// render-thread traffic begins. Keeping this script as a compatibility shim
// prevents the retired, incorrectly mapped managed hook from being enabled by
// an older mod.toml while preserving existing script discovery.
[Script]
public sealed class OriginsCityStylePostProcessRouter : Script
{
    public override void Main()
    {
        Debug.LogToHost(
            "Origins RockOn remains enabled; the host confines full-screen post-process draws to each viewport and applies the verified bloom-clear and Gaussian view-origin fixes."
        );
    }
}
