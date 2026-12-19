// Plugin.Field.cs - Mutually Multiplying Mega Barrels 1.1.0: the Guiding Lands.
//
// The Guiding Lands is not a quest: no quest callback comes and there is no quest state to read, so before 1.1.0 every root
// there was refused (R2: not in a quest). Step 4b reads the stage as SharpPluginLoader's Area.CurrentStage does (sMhArea + 0xD328, only on
// frames whose area is ready, after a readable check) and treats being in the Guiding Lands as a quest with id 0: entering it begins a quest as the enter callback does
// (BeginQuest: a new epoch with the table cleared, the chain and the hit judge start afresh), and leaving it (another stage read
// on a ready frame) ends it as the leave callback does (EndQuest). In the field the quest state step only waits
// QuestBaselineAfterS after the entry (StepQuestState); the other QuestOk conditions (area ready, no hold, no pending callback,
// tracking complete) are the same as in a quest.

using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

public partial class Plugin
{
    private bool _inField;              // in the Guiding Lands, treated as a quest with id 0 (_inQuest is true too)
    private long _fieldNextRead;        // the next frame the stage is read while not in a quest
    private bool _fieldReadFailedNoted;
    private uint _fieldLastStage = uint.MaxValue;
    private bool _fieldWaitBusy;        // a quest or the field just ended: no field entry before the next area change
    private const string AreaSingleton = "sMhArea";
    private const int AreaStageOffset = 0xD328;   // 54056, SharpPluginLoader 2.0.0 Area.CurrentStage

    /// <summary>step 4b: enter or leave the Guiding Lands (reads the stage only on frames whose area is ready).</summary>
    private void StepField(long frame, long now)
    {
        if (_busyReason is not null)
        {
            _fieldWaitBusy = false;   // the area changed (loading): the field may be entered again after it
            return;
        }
        if (_inQuest && !_inField)
            return;   // a real quest: nothing to do here
        if (!_inField && frame < _fieldNextRead)
            return;   // outside quests the stage is read every 30 frames; in the field every frame
        _fieldNextRead = frame + 30;
        bool gl;
        try
        {
            // the same read as SharpPluginLoader's Area.CurrentStage (sMhArea + 0xD328), with a readable check first: no game call
            var inst = SingletonManager.GetSingleton(AreaSingleton)?.Instance ?? 0;
            if (inst == 0 || !IsReadable(inst + AreaStageOffset, 4))
                gl = false;
            else
            {
                var v = MemoryUtil.Read<uint>(inst + AreaStageOffset);
                gl = v == (uint)Stage.GuidingLands;
                if (v != _fieldLastStage)
                {
                    _fieldLastStage = v;
                    Note("QUEST", $"QUEST field: stage {v}{(gl ? " (the Guiding Lands)" : "")}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!_fieldReadFailedNoted)
            {
                _fieldReadFailedNoted = true;
                Note("QUEST", $"QUEST field: the stage could not be read ({ex.GetType().Name}); the Guiding Lands is not detected while it fails");
            }
            gl = false;
        }
        if (gl && !_inField && !_fieldWaitBusy)
        {
            Note("QUEST", "QUEST field enter: the Guiding Lands (no quest callback there), treated as a quest with id 0");
            BeginQuest("field enter (Guiding Lands)", 0, frame, now);
            _inField = true;
        }
        else if (!gl && _inField)
        {
            Note("QUEST", "QUEST field leave: not in the Guiding Lands any more");
            EndQuest("field leave (Guiding Lands)", frame, now);
        }
    }
}
