using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Characters;

// A manual, read-only diagnostic for the investigation data attached to KO'd
// enemies. It deliberately does not fabricate evidence or mark bodies scanned;
// we first need to identify the exact handoff skipped by Deathstroke's kill path.
// Disabled: keyboard auto-repeat made the old whole-world body scan unsafe.
// The replacement will trace the specific body creation event instead.
// [Script]
public sealed class DeathstrokeCorpseEvidence : Script
{
    public override void Main() => Debug.LogToHost(
        "Deathstroke corpse-evidence trace armed: after P2 defeats a thug, press F8 to inspect the bodies' native investigation data."
    );

    public override void OnKeyDown(Keys key)
    {
        if (key != Keys.F8)
        {
            return;
        }

        try
        {
#pragma warning disable CS0618 // manual diagnostic, never executed on tick
            var bodies = GameObject.FindObjectsSlow<RDeadBody>()
                .OrderBy(body => body.Ptr)
                .ToArray();
#pragma warning restore CS0618

            Debug.LogToHost($"Corpse-evidence trace: found {bodies.Length} RDeadBody actor(s).");
            foreach (var body in bodies)
            {
                var evidence = body.EvidenceInfo;
                var evidenceName = evidence is null ? "null" : evidence.GetPathName();
                Debug.LogToHost(
                    $"Corpse {body.GetPathName()}: evidence={evidenceName}; "
                    + $"index={body.GetEvidenceIndex()}; xraySet={body.XRaySet}; "
                    + $"bodyName='{body.BodyName}'; preset={body.PresetCharacterType?.GetPathName() ?? "null"}."
                );
            }
        }
        catch (Exception exception)
        {
            Debug.LogToHost(
                $"Corpse-evidence trace failed safely: {exception.GetType().Name}: {exception.Message}"
            );
        }
    }
}
