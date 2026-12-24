// The supported mods: one entry per mod, found by its exact IPlugin.Name. Row ids are "<folder name>.<setting>" and are
// the keys of the values kept in ModMenuSettings.json. Each row reaches the mod's own live settings by reflection (mostly its
// private field _config); a row whose setting is missing in the installed version shows "Not found", the rest still work.
// Mods that draw a settings screen of their own have only the on/off row here (Own in Bindings.cs).
//
// Several settings that nobody sets one by one are shown as one box (OneBox). They stay rows of their own underneath: found, set and
// saved under their own ids. Never drop or rename a row id: a player's saved choice hangs on it.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using SharpPluginLoader.Core;

namespace EmbeddedModMenu
{
    internal sealed partial class Menu
    {
        private List<Entry> BuildKnown()
        {
            var list = new List<Entry>
            {
                // reads Enabled, Speed and its private table _special (SpecialSpeeds) on every action
                E("DualBladesSpeed",
                    T("Dual Blades Speed", "双剣の攻撃を速く"),
                    T("Faster attacks while you have Dual Blades equipped.", "双剣を持っている間、攻撃が速くなります。"), null,
                    Switch("DualBladesSpeed.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    Slider("DualBladesSpeed.Speed", T("Attack speed", "攻撃の速さ"), GameSpeed, 1f, 10f, 0.5f, 2f, Times, p => FloatOf(p, "_config", "Speed")),
                    Slider("DualBladesSpeed.Special", T("Demon Mode movement", "鬼人化中の移動"),
                        T("Walking and turning in Demon Mode. x1 is the game's own speed.", "鬼人化中に歩く速さと、向きを変える速さです。1 倍はゲームのままです。"),
                        1f, 10f, 0.5f, 2f, Times, DualBladesSpecial)),

                // reads Enabled and ReleaseWaitGuardStart every frame
                E("SnsQuickGuard",
                    T("SnS Quick Guard", "片手剣のすぐガード"),
                    T("Guard at once, even in the middle of a Sword & Shield attack.", "片手剣の攻撃の途中でも、すぐガードできます。"), null,
                    Switch("SnsQuickGuard.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    // "Quick release" = ReleaseWaitGuardStart turned around (on = false: the guard ends the moment the button is
                    // let go, even during the guard start motion)
                    Box("SnsQuickGuard.QuickRelease", T("Quick release", "すぐ解く"),
                        T("The guard ends the moment you let go of the button, even while it is still starting.", "ボタンを離した瞬間に、構え始めの途中でもガードを解きます。"),
                        false, p => Not(BoolOf(p, "_config", "ReleaseWaitGuardStart")))),

                E("SnsClawInstant",
                    T("SnS Clutch Claw Instant Uppercut", "クラッチクローの昇竜をすぐ出す"),
                    T("Use the Clutch Claw while evading to start the uppercut at once.", "回避の最中にクラッチクローを使うと、すぐ昇竜が出ます。"), null,
                    Switch("SnsClawInstant.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    Slider("SnsClawInstant.WindupSpeed", T("Uppercut speed", "昇竜の速さ"), ClawSpeedHelp, 0.1f, 5f, 0.1f, 2f, Times, p => ClawSpeed(p, "WindupSpeed")),
                    Slider("SnsClawInstant.TenderizeSpeed", T("Tenderize speed", "傷つけ攻撃の速さ"), ClawSpeedHelp, 0.1f, 5f, 0.1f, 1.5f, Times, p => ClawSpeed(p, "TenderizeSpeed"))),

                // takes a changed Scale / RadiusScale while the game runs, after it has stayed the same for a moment
                E("SnsLongReach",
                    T("SnS Long Reach", "片手剣のリーチを伸ばす"),
                    T("Your Sword & Shield attacks reach farther.", "片手剣の攻撃が、遠くまで届きます。"), null,
                    Switch("SnsLongReach.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    Slider("SnsLongReach.Scale", T("Reach", "届く距離"), ReachHelp, 0.25f, 5f, 0.25f, 2f, Times, p => FloatOf(p, "_config", "Scale")),
                    Slider("SnsLongReach.RadiusScale", T("Hit thickness", "当たりの太さ"), ReachHelp, 0.25f, 5f, 0.25f, 2f, Times, p => FloatOf(p, "_config", "RadiusScale"))),

                E("PouchResetKey",
                    T("Pouch Reset Key", "ポーチを戻すキー"),
                    T("One key puts your pouches back to what you set out with. It is PageDown unless you changed it.",
                      "キー 1 つで、ポーチを出発したときの中身に戻します。変えていなければ PageDown です。"),
                    T("Ctrl + the key remembers what you carry now instead. After turning the mod off and on, do that once or set out again.",
                      "Ctrl を押しながらキーを押すと、いまの中身を覚えます。この MOD を切って入れ直したときは、それを 1 回するか、出発し直してください。"),
                    Switch("PouchResetKey.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    Box("PouchResetKey.AutoRestore", T("Reset in town too", "拠点に戻ったら戻す"),
                        T("Does the same by itself when you are back from a quest, an expedition or the Guiding Lands.",
                          "クエスト、探索、導きの地から拠点に戻ると、キーと同じことを自動でします。"),
                        false, p => BoolOf(p, "_config", "AutoRestore")),
                    Box("PouchResetKey.MakeRoomForPickups", T("Make room for pickups", "拾う物の空きを作る"),
                        T("Before the item pouch is full, items you picked up go to the item box. What you set out with, crafted or took from the box stays.",
                          "アイテムポーチがいっぱいになる前に、拾ったアイテムをアイテムボックスへ送ります。持って出た物、調合した物、ボックスから出した物は残ります。"),
                        false, p => BoolOf(p, "_config", "MakeRoomForPickups"))),

                // DoubleConfirmSkip reads all of these live and never writes its json after load, so they are kept in
                // ModMenuSettings.json. See ConfirmMaster / ConfirmPart.
                E("DoubleConfirmSkip",
                    T("Skip Double Confirmations", "二重の確認をなくす"),
                    T("Answers the questions the game asks again and again.", "ゲームが何度も出す確認に、代わりに答えます。"), null,
                    Switch("DoubleConfirmSkip.Enabled", ConfirmMaster),
                    Box("DoubleConfirmSkip.YesNoEnabled", T("Answer yes/no questions", "はい・いいえに答える"),
                        T("Only questions you have answered with Yes once. Said No before? When it appears, press Shift and hold it while you choose Yes. Keep holding for the next ones.",
                          "一度「はい」と答えた確認にだけ答えます。前に「いいえ」と答えた確認は、出てから Shift を押し、押したまま「はい」を選ぶと覚えます。続けて出る確認にも、押したままで効きます。"),
                        true, p => ConfirmPart(p, "yesNo", BoolOf(p, "_config", "YesNoEnabled"), true)),
                    // nobody accepts his own quests by hand and joined ones by the mod: one box
                    OneBox(T("Accept quest tickets", "クエストの受注を進める"),
                        T("Presses Accept for your own quests, for quests you join and for SOS. Hold Shift to get the usual ticket.",
                          "自分のクエスト、参加するクエスト、救難信号で、「受注する」を押します。Shift を押していれば、いつもの受注の画面が出ます。"), true,
                        Box("DoubleConfirmSkip.AcceptEnabled", null, null, true, p => ConfirmPart(p, "accept", BoolOf(p, "_config", "AcceptEnabled"), true)),
                        Box("DoubleConfirmSkip.AcceptOwn", null, null, true, p => ConfirmPart(p, "accept", BoolOf(p, "_config", "AcceptOwn"), false)),
                        Box("DoubleConfirmSkip.AcceptJoin", null, null, true, p => ConfirmPart(p, "accept", BoolOf(p, "_config", "AcceptJoin"), false))),
                    Box("DoubleConfirmSkip.RetireEnabled", T("Abandon quests in one step", "リタイアを 1 回で済ませる"),
                        T("After Abandon Quest you go straight back to your base. Hold Shift to get the usual list.",
                          "リタイアを選ぶと、2 回目の選択なしで拠点へ戻ります。Shift を押していれば、いつもの選択が出ます。"),
                        true, p => ConfirmPart(p, "retire", BoolOf(p, "_config", "RetireEnabled"), true)),
                    Adv(Needs("DoubleConfirmSkip.AcceptEnabled",
                        Slider("DoubleConfirmSkip.AcceptDelayFrames", T("Wait before Accept", "「受注する」までの待ち"),
                            T("Raise it when quests are not accepted. 60 frames are one second at 60 fps.", "受注がうまく進まないときに増やします。60 fps なら、60 コマで 1 秒です。"),
                            1f, 180f, 1f, 2f, TF("%.0f frames", "%.0f コマ"), p => ConfirmPart(p, "accept", IntOf(p, "_config", "AcceptDelayFrames", 1, 180), false))))),

                // reads _config.Enabled on every draw (a toggle key, if one is set in its json, flips it and saves it)
                E("SnsBurstFirst",
                    T("SnS Slinger Burst First", "片手剣の強化撃ち優先"),
                    T("Drawing your Sword & Shield switches the Slinger to Slinger Burst.", "片手剣を抜くと、スリンガーを強化撃ちに切り替えます。"),
                    T("A change works from the next time you draw.", "入り切りは、次に抜いたときから効きます。"),
                    Switch("SnsBurstFirst.Enabled", p => BoolOf(p, "_config", "Enabled"))),

                E("SlingerAutoLoad",
                    T("Slinger Auto Load", "スリンガー自動装てん"),
                    T("Picks up Slinger ammo near you by itself.", "近くのスリンガーの弾を、自動で拾います。"),
                    T("F11 switches it too, and Insert picks up one ammo, unless you changed these keys.", "変えていなければ、F11 でも切り替わり、Insert で 1 つ拾います。"),
                    // state in _store.Value.Enabled, see StoreSetEnabled
                    Switch("SlingerAutoLoad.Enabled", StoreSetEnabled, store: false),
                    Slider("SlingerAutoLoad.RangeMeters", T("Pickup range", "拾う距離"), null, 1f, 30f, 1f, 15f, Meters, p => SlingerRange(p, "RangeMeters")),
                    Slider("SlingerAutoLoad.MaxHeightMeters", T("Height difference", "高さの差"), HeightHelp, 0.5f, 10f, 0.5f, 3f, Meters, p => SlingerRange(p, "MaxHeightMeters")),
                    Folded(T("Ammo types", "弾の種類"), null, SlingerTypeRows())),

                // reads Enabled, FaintSpeed and TentSpeed every frame (off: no faster motions, and the shortened waits are set back)
                E("TravelQuick",
                    T("Travel Quick", "移動の場面を短くする"),
                    T("Shortens departures, landings, the return after a faint and the tent.", "出発、着地、力尽きたあとの復帰、テントの出入りを短くします。"), null,
                    Switch("TravelQuick.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    Slider("TravelQuick.FaintSpeed", T("Back after a faint", "力尽きたあとの復帰"),
                        T("Shortens the fade to black and getting up at the camp. The cart ride stays as it is. x1 is the game's own speed.",
                          "暗くなるまでの時間と、キャンプで起き上がるまでを短くします。荷車で運ばれる間はそのままです。1 倍はゲームのままの速さです。"),
                        1f, 10f, 0.5f, 5f, Times, p => FloatOf(p, "_config", "FaintSpeed")),
                    Slider("TravelQuick.TentSpeed", T("Tent in and out", "テントの出入り"),
                        T("Shortens walking in and out and the fades to black. x1 is the game's own speed.",
                          "歩いて出入りする間と、暗くなる時間・明るくなる時間を短くします。1 倍はゲームのままの速さです。"),
                        1f, 10f, 0.5f, 5f, Times, p => FloatOf(p, "_config", "TentSpeed"))),

                // reads these _config values every frame
                E("PickupAll",
                    T("Pickup All", "拾える物を自動で拾う"),
                    T("Picks up things as you walk past them.", "そばを通るだけで拾います。"),
                    T("Slinger ammo is not included. The mod Slinger Auto Load does that.", "スリンガーの弾は拾いません。それは「スリンガー自動装てん」の役目です。"),
                    Switch("PickupAll.Enabled", p => BoolOf(p, "_config", "Enabled")),
                    OneLine(T("Pick up", "拾う物"),
                        T("Gathering also takes items on the ground. Insects are spots with Flashflies, Thunderbugs and the like.",
                          "「採取」は、落ちているアイテムも拾います。「虫」は、雷光虫などの集まる所です。"),
                        Box("PickupAll.PickDrops", T("Shiny drops", "落とし物"), null, true, p => BoolOf(p, "_config", "PickDrops")),
                        Box("PickupAll.PickTracks", T("Tracks", "痕跡"), null, true, p => BoolOf(p, "_config", "PickTracks")),
                        Box("PickupAll.PickGathering", T("Gathering", "採取"), null, true, p => BoolOf(p, "_config", "PickGathering")),
                        Box("PickupAll.PickInsects", T("Insects", "虫"), null, true, p => CheckedBy(p, "_insectOk", BoolOf(p, "_config", "PickInsects")))),
                    Needs("PickupAll.PickDrops", Slider("PickupAll.DropRangeMeters", T("Shiny drops range", "落とし物の距離"), null, 1f, 50f, 1f, 15f, Meters, p => FloatOf(p, "_config", "DropRangeMeters"))),
                    Needs("PickupAll.PickTracks", Slider("PickupAll.TrackRangeMeters", T("Tracks range", "痕跡の距離"), null, 1f, 50f, 1f, 15f, Meters, p => FloatOf(p, "_config", "TrackRangeMeters"))),
                    Needs("PickupAll.PickGathering", Slider("PickupAll.GatherRangeMeters", T("Gathering range", "採取の距離"), null, 1f, 30f, 0.5f, 4f, Meters, p => FloatOf(p, "_config", "GatherRangeMeters"))),
                    Needs("PickupAll.PickInsects", Slider("PickupAll.InsectRangeMeters", T("Insects range", "虫の距離"), null, 1f, 30f, 0.5f, 4f, Meters, p => FloatOf(p, "_config", "InsectRangeMeters"))),
                    Slider("PickupAll.MaxHeightMeters", T("Height difference", "高さの差"), HeightHelp, 0.5f, 20f, 0.5f, 5f, Meters, p => FloatOf(p, "_config", "MaxHeightMeters")),
                    OneBox(T("Make room when a pouch is full", "ポーチがいっぱいなら空ける"),
                        T("A full item pouch goes back to what you set out with, and materials go to the item box. Needs the mod Pouch Reset Key.",
                          "アイテムポーチは出発したときの中身に戻し、素材はアイテムボックスへ送ります。MOD「ポーチを戻すキー」が要ります。"), false,
                        Box("PickupAll.AutoPouchReset", null, null, true, p => BoolOf(p, "_config", "AutoPouchReset")),
                        Box("PickupAll.AutoSendMaterials", null, null, true, p => BoolOf(p, "_config", "AutoSendMaterials")))),

                // reads Enabled at the top of every OnUpdate and its screen settings every frame. FastForwardGauges works only
                // when its gauge code check passed at load (_gaugeOk), SellOverflow only when its sell code check did (_sellOk).
                E("QuestEndAuto",
                    T("Quest End Auto", "クエストのあとを飛ばす"),
                    T("Goes through the screens after a quest for you.", "クエストのあとの画面を、代わりに進めます。"), null,
                    Switch("QuestEndAuto.Enabled", p => WhenReady(p, x => BoolOf(x, "_config", "Enabled"))),
                    Box("QuestEndAuto.SendAllToBox", T("Send rewards to the box", "報酬をボックスへ送る"),
                        T("All at once, and only when everything fits.", "全部入るときだけ、まとめて送ります。"),
                        true, p => ReadySub(p, BoolOf(p, "_config", "SendAllToBox"))),
                    // (a new install of 1.1.0 has it off, later ones on: the reset asks the installed version)
                    Sub(Needs("QuestEndAuto.SendAllToBox", AskDefault("SellOverflow", Box("QuestEndAuto.SellOverflow", T("Sell what does not fit", "入りきらない分は売る"),
                        T("At the game's normal price.", "ゲームのいつもの値段で売ります。"),
                        true, p => ReadySub(p, CheckedBy(p, "_sellOk", BoolOf(p, "_config", "SellOverflow"))))))),
                    OneBox(T("Skip result screens", "結果の画面を進める"),
                        T("Zenny, the HR and MR gauges, the result list and the multiplayer contribution page.", "ゼニー、HR と MR のゲージ、結果の一覧、マルチプレイの貢献の画面です。"), false,
                        Box("QuestEndAuto.SkipMoneyScreens", null, null, true, p => ReadySub(p, BoolOf(p, "_config", "SkipMoneyScreens"))),
                        Box("QuestEndAuto.FastForwardGauges", null, null, true, p => ReadySub(p, CheckedBy(p, "_gaugeOk", BoolOf(p, "_config", "FastForwardGauges")))),
                        Box("QuestEndAuto.SkipContribution", null, null, true, p => ReadySub(p, BoolOf(p, "_config", "SkipContribution"))))),

                // reads Enabled on every Decide press; MaxTickets for every meld (kept within 1..40); ChatMessage and BoxAuto
                // when they are used. BoxAuto works only when its own load checks passed (_boxOk).
                E("MeldTicket40",
                    T("Meld Ticket 40", "錬金チケットをまとめて使う"),
                    T("Uses many melding tickets at once, without the number screen.", "錬金チケットを、枚数を選ぶ画面なしでまとめて使います。"),
                    T("Hold Shift to get the game's own screen.", "Shift を押している間は、いつもの画面が出ます。"),
                    Switch("MeldTicket40.Enabled", p => MeldStops(p, WhenReady(p, x => BoolOf(x, "_config", "Enabled")))),
                    Slider("MeldTicket40.MaxTickets", T("Tickets per meld", "1 回に使う枚数"), T("Fewer when you have fewer.", "持っている枚数が少なければ、その枚数です。"),
                        1f, 40f, 1f, 40f, TF("%.0f tickets", "%.0f 枚"),
                        p => LockWhile(ReadySub(p, IntOf(p, "_config", "MaxTickets", 1, 40)), MeldStopped(p), CheckStopped)),
                    Box("MeldTicket40.BoxAuto", T("Collect the results", "結果を受け取る"),
                        T("Moves them to your item box and closes the appraisal box, but only when everything fits.", "全部入るときだけ、アイテムボックスに受け取って、鑑定の箱を閉じます。"),
                        true, p => LockWhile(CheckedBy(p, "_boxOk", BoolOf(p, "_config", "BoxAuto")), AnyOf(MeldStopped(p), LiveFlag(p, "_boxCodeChanged", false)), CheckStopped)),
                    Adv(Box("MeldTicket40.ChatMessage", T("Chat messages", "チャットで知らせる"),
                        T("The number of tickets, the result, and why it stopped.", "使う枚数、結果、止まったわけを出します。"),
                        true, p => ReadySub(p, BoolOf(p, "_config", "ChatMessage"))))),

                // main switch through its own SetEnabled, not kept in ModMenuSettings.json (see SteamAutoPressSwitch). The other
                // settings are read live while it is on; the "Fast" box is kept in ModMenuSettings.json, the fuel multiplier is not
                // (it never saves its json after load).
                E("SteamAutoPress",
                    T("Steamworks Auto Press", "蒸気機関を自動で押す"),
                    T("Presses the right Steamworks keys for you.", "蒸気機関の正しいキーを、代わりに押します。"),
                    T("Ctrl + End switches it too, unless you changed the key.", "変えていなければ、Ctrl + End でも切り替わります。"),
                    WithHelp(T("Not remembered. The next time you start the game, it is off again unless its own settings file says otherwise.",
                               "ここでの入り切りは覚えません。次にゲームを始めると、MOD 自身の設定ファイルで変えていなければ、切れています。"),
                        Switch("SteamAutoPress.Enabled", SteamAutoPressSwitch, store: false)),
                    // one box for the movie skip and every Fast setting (AutoRestart and EvenRounds stay in SteamAutoPress.json), and the
                    // fuel multiplier of SteamAutoPress 1.2.0 and later (hidden with an older version; the plugin reads it live)
                    Box("SteamAutoPress.Fast", T("Fast mode", "速く回す"),
                        T("Skips the jackpot movie and shortens the waits.", "大当たりの動画を飛ばし、待ちを短くします。"), true, SteamFastAll),
                    new Row { Id = "SteamAutoPress.FuelMultiplier", Label = T("Fuel multiplier", "燃料の倍率"),
                              Help = T("Used instead of the game's x10 fuel while the mod is on. Not remembered when you close the game.",
                                       "この MOD が入っている間、ゲームの燃料 10 倍の代わりに使います。ゲームを閉じると忘れます。"),
                              IsSlider = true, Min = 1f, Max = 1000f, Step = 1f, Default = 10f, StoreOverride = false, HideMissing = true,
                              UnitFmt = TF("x%.0f", "%.0f 倍"), Bind = p => CheckedBy(p, "_multOk", IntOf(p, "_config", "FuelMultiplier", 1, 1000)) }),

                // works only at game start: a locked state row (see DrawLimitState), not kept in ModMenuSettings.json
                E("DrawLimitRaise",
                    T("Guiding Lands Draw Limit Raise", "導きの地の描く数を広げる"),
                    T("Helps against crashes in the Guiding Lands.", "導きの地でゲームが落ちるのを防ぎます。"), null,
                    WithHelp(T("It works from the start of the game, so it cannot be switched here. To turn it off, set Enabled to false in DrawLimitRaise.json and restart the game.",
                               "ゲームの起動のときから働くので、ここでは切れません。止めるときは、DrawLimitRaise.json の Enabled を false にして、起動し直します。"),
                        Switch("DrawLimitRaise.Patched", DrawLimitState, store: false))),

                // reads _config.Enabled and Mode (1..3) at every OnUpdate; a new mode applies to monsters not hit yet. Its private bool _ready is false when its startup checks failed.
                E("Shiny Drops Galore",
                    T("Shiny Drops Galore", "光る落とし物を一度に落とす"),
                    T("Large monsters drop many shiny drops at once when they are hit.", "大型モンスターが、攻撃を受けると、光る落とし物を一度にたくさん落とします。"), null,
                    Switch("ShinyDropsGalore.Enabled", p => WhenReady(p, x => BoolOf(x, "_config", "Enabled"))),
                    Choice("ShinyDropsGalore.Mode", T("How many", "落とし方"),
                        T("The limit is how many shiny drops the monster can normally drop; with the second choice it never runs out. A change counts for monsters not hit yet.",
                          "「上限」は、そのモンスターがふつうに落とせる数です。2 番目は、いくら拾っても尽きません。変えると、まだ攻撃を受けていないモンスターから効きます。"),
                        1, p => WhenReady(p, x => IntOf(x, "_config", "Mode", 1, 3), StoppedNoChange),
                        T("First hit: 10 times the limit", "最初の一撃で、上限の 10 倍"),
                        T("Every hit: up to the limit", "一撃ごとに、上限まで"),
                        T("First hit: 60 drops", "最初の一撃で、60 個"))),

                // reads _config.Enabled at every OnUpdate while its load checks passed (private static int _modReady = 1);
                // see BarrelsReady (also its chain switched off for this start: ChainOffForStart). ClearNow (1.2.0 or later)
                // is taken at once and set back to false by the mod.
                E("Mutually Multiplying Mega Barrels",
                    T("Mutually Multiplying Mega Barrels", "互乗起爆大タル爆弾"),
                    T("When your Mega Barrel Bomb blows up, more fly in for as long as they hit the monster.", "自分の大タル爆弾G が爆発すると、モンスターに当たり続ける間、次の大タル爆弾G が飛んできます。"), null,
                    Switch("MultiplyingMegaBarrels.Enabled", p => BarrelsReady(p, BoolOf(p, "_config", "Enabled"), true)),
                    new Row { Id = "MultiplyingMegaBarrels.ClearNow", Button = true, StoreOverride = false, Label = T("Clear leftover barrels", "残った大タル爆弾G を消す"),
                              Help = T("In a quest or the Guiding Lands. The barrels you placed yourself stay.", "クエスト中か、導きの地で使えます。自分で置いた大タル爆弾G は残ります。"),
                              Bind = p => BarrelsReady(p, BoolOf(p, "_config", "ClearNow"), false) }),

                // The mods below draw their settings themselves (OnImGuiRender): a title, one line and the on/off row here (see Own), their own
                // screen under it. A mod without a bool _config.Enabled gets "Not found" at the on/off row; its own screen is shown all the same.
                Own("AttackFaster",
                    T("Attack Faster with Any Weapon", "全武器の攻撃を速く"),
                    T("Faster attacks with all 14 weapons.", "全 14 武器の攻撃が速くなります。")),
                Own("LongReach",
                    T("Long Reach with Any Color Aura", "全武器のリーチと好きな色のオーラ"),
                    T("All 14 weapons reach farther, and an aura shows the longer part.", "全 14 武器が遠くまで届きます。伸びたぶんは、オーラで光ります。")),
                Own("QuickGuard",
                    T("Quick Guard with Any Guard Weapon", "どのガード武器でもすぐガード"),
                    T("Guard at once in the middle of an attack: Great Sword, Sword & Shield, Lance, Gunlance and Charge Blade.", "攻撃の途中でも、すぐガードできます。大剣、片手剣、ランス、ガンランス、チャージアックスで使えます。")),
                Own("LancePierceFlurry",
                    T("Lance Pierce and Flurry", "ランスの貫通と連続突き"),
                    T("Lance thrusts pierce and hit several times, the third thrust becomes a flurry, and counters hit harder.", "ランスの突きが貫通して何度も当たり、三段目は連続突きになります。カウンターの威力も上がります。")),
                Own("SlingerMegaBarrel",
                    T("Slinger Mega Barrel Bomb", "スリンガーで大タル爆弾G"),
                    T("Shoots a Mega Barrel Bomb with your slinger.", "スリンガーで大タル爆弾G を撃ち出します。")),
                Own("AutoMeal",
                    T("Auto Meal", "オート食事"),
                    T("Eats a canteen meal for you after every quest and when you start the game.", "クエストから帰ったときと、ゲームを始めたときに、代わりに食事をします。"),
                    T("Each meal costs one Gourmet Voucher.", "1 回ごとに、高級お食事券を 1 枚使います。")),
                Own("HuntInFirstPerson",
                    T("Hunt in First Person", "一人称視点で狩る"),
                    T("See the hunt through your hunter's own eyes.", "自分のハンターの目から見た視点で遊べます。"),
                    now: T("First person now", "いま一人称にする"),
                    nowHelp: T("Only for now. The box below decides how the game starts.", "いまの見え方だけを変えます。ゲームを始めたときの見え方は、下で決めます。")),
                Own("GuardEverything",
                    T("Guard Everything", "何でもガード"),
                    T("With the Guard Up skill you can guard attacks that cannot be guarded, novas too.", "スキルのガード強化を付けると、大技のような、ガードできない攻撃もガードできます。")),
                // for the Sword & Shield alone; NoMountBuildup is the one for all weapons
                Older(T("SnS No Mount", "片手剣の攻撃で乗らない"),
                      T("Your Sword & Shield attacks no longer build up mounting.", "片手剣の攻撃で、乗り蓄積が入らなくなります。"),
                      Own("SnsNoMount",
                          T("No Mount Buildup", "乗り蓄積なし"),
                          T("Your attacks no longer build up mounting.", "自分の攻撃で、乗り蓄積が入らなくなります。"))),
                Own("NoMountBuildup",
                    T("No Mount Buildup", "乗り蓄積なし"),
                    T("Your attacks no longer build up mounting.", "自分の攻撃で、乗り蓄積が入らなくなります。")),
                Own("AttacksWound",
                    T("Normal Attacks Wound Monsters", "攻撃するだけで傷が付く"),
                    T("With the Clutch Claw Boost skill, your normal attacks wound monsters too.", "スキルのクラッチ攻撃強化を付けると、攻撃するだけで傷が付きます。")),
                Own("EldersealDragonBoost",
                    T("Elderseal Dragon Boost", "龍封力で龍属性アップ"),
                    T("Weapons with elderseal deal more dragon damage.", "龍封力のある武器の、龍属性ダメージが上がります。")),
                Own("TargetOnlyYou",
                    T("Monsters Target Only You", "自分だけ狙われる"),
                    T("With the Provoker skill, monsters go for you and stay on you.", "スキルの陽動攻撃を付けると、モンスターが自分を狙い続けます。")),
            };
            return InOrder(list).ToList();
        }

        // The order of the list: by the English title in every language, so a mod is always at the same place. Mods this menu does not
        // know come last, by name.
        private static IEnumerable<Entry> InOrder(IEnumerable<Entry> list) =>
            list.OrderBy(e => e.Generic).ThenBy(e => e.Title?.En ?? e.PluginName, StringComparer.OrdinalIgnoreCase);

        private static Row WithHelp(Txt help, Row r) { r.Help = help; return r; }

        // the title and the line for the versions of a mod that have no settings screen of their own yet (see NameByVersion)
        private static Entry Older(Txt title, Txt desc, Entry e) { e.OldTitle = title; e.OldDesc = desc; return e; }

        // "%.3g" writes 1.5 as "1.5" and 2 as "2"
        private static readonly Txt Times = TF("x%.3g", "%.3g 倍");
        private static readonly Txt Meters = TF("%.3g m", "%.3g m");
        private static readonly Txt GameSpeed = T("x1 is the game's own speed.", "1 倍はゲームのままの速さです。");
        private static readonly Txt ClawSpeedHelp = T("x1 is the game's own speed. This works even while the box above is off.", "1 倍はゲームのままの速さです。上の「入れる」を切っていても効きます。");
        private static readonly Txt ReachHelp = T("x1 is the game's own size. A change works a moment after you let go of the slider.", "1 倍はゲームのままです。つまみを離してから、少しして効きます。");
        private static readonly Txt HeightHelp = T("How far above or below you things may lie.", "上や下に、どれだけ離れた物まで拾うかです。");
        private static readonly Txt StoppedNoChange = T("Cannot be changed while the mod is stopped.", "止まっている間は選べません。");

        // ---------- DualBladesSpeed ----------
        // keeps SpecialSpeeds in a private Dictionary<(int, int), float> _special built in OnLoad. Its defaults are the Demon
        // Mode walk, walk end, turn and walk turn (3:101-3:104); the slider rewrites the ones of those that exist.
        private static Binding DualBladesSpecial(IPlugin p)
        {
            var f = FindField(p.GetType(), "_special") ?? throw new MissingMemberException2("_special");
            if (f.GetValue(p) is not IDictionary d) throw new MissingMemberException2("_special is not a dictionary");
            var keys = new object[] { (3, 101), (3, 102), (3, 103), (3, 104) };
            var present = new List<object>();
            foreach (var k in keys) { try { if (d.Contains(k)) present.Add(k); } catch { } }
            if (present.Count == 0) throw new MissingMemberException2("_special has none of 3:101-3:104");
            if (d[present[0]] is not float) throw new MissingMemberException2("_special values are not float");
            return new Binding
            {
                Get = () => f.GetValue(p) is IDictionary x && x[present[0]] is float v ? v : 0f,
                Set = v => { if (f.GetValue(p) is IDictionary x) foreach (var k in present) x[k] = v; },
            };
        }

        // ---------- SnsClawInstant ----------
        // copies WindupSpeed / TenderizeSpeed into a private table in BuildSpeeds(): called again after each change
        private static Binding ClawSpeed(IPlugin p, string name)
        {
            var build = FindMethod(p.GetType(), "BuildSpeeds", Type.EmptyTypes) ?? throw new MissingMemberException2("BuildSpeeds()");
            return FloatOf(p, "_config", name, () => build.Invoke(p, null));
        }

        // ---------- DoubleConfirmSkip ----------
        // reads _config.Enabled (master) and each part's switch at every hook call or frame. For this menu it keeps, set at
        // the end of its OnLoad: private bool _ready (Enabled at load and at least one part ready), per part ("yesNo",
        // "accept", "retire") private bool _<part>Ready (the part's hooks are created and enabled) and private string
        // _<part>State ("on", "off-at-load", "not-421810", "check-failed", "reloaded", "hook-failed", "error"; "loading" until
        // its OnLoad has finished). A part that is not ready does nothing whatever its switch says, so its rows are locked.
        private static readonly string[] ConfirmParts = { "yesNo", "accept", "retire" };

        private static readonly Txt ConfirmOffAtLoad =
            T("It was off when the game started. To use it, set Enabled to true in its settings file and restart the game.",
              "起動のときに切れていました。使うときは、この MOD の設定ファイルの Enabled を true にして、起動し直してください。");
        private static readonly Txt ConfirmNotThisGame =
            T("It needs game version 15.23.", "ゲームの版が 15.23 のときだけ使えます。");
        private static readonly Txt ConfirmAllStopped =
            T("It stopped itself. The reason is under each part below.", "自分で止まりました。わけは、下のそれぞれの所に出ています。");
        private static readonly Txt ConfirmPartStopped =
            T("This part stopped itself when the game started. SharpPluginLoader's log says why.",
              "この部分は、ゲームの起動のときに自分で止まりました。わけは SharpPluginLoader の記録に出ています。");
        private static readonly Txt ConfirmReloaded =
            T("It was replaced while the game was running. Restart the game.", "ゲームの途中で入れ替えられました。ゲームを起動し直してください。");

        private static string ConfirmStateOf(IPlugin p, string part)
        {
            var f = FindField(p.GetType(), "_" + part + "State");
            return f != null && f.FieldType == typeof(string) ? f.GetValue(f.IsStatic ? null : p) as string : null;
        }

        // the master switch: _config.Enabled through WhenReady (locked and shown off while _ready is false); the note says why
        // when the reason is the same for all three parts, otherwise each part's box says it
        private static Binding ConfirmMaster(IPlugin p)
        {
            if (FlagOf(p, "_yesNoReady") == null) throw new MissingMemberException2("_yesNoReady");
            var states = ConfirmParts.Select(x => ConfirmStateOf(p, x)).ToArray();
            if (states.Any(s => s == "loading")) throw new NotReadyException("DoubleConfirmSkip has not finished its OnLoad yet");
            var note = states.All(s => s == "off-at-load") ? ConfirmOffAtLoad
                     : states.All(s => s == "not-421810") ? ConfirmNotThisGame
                     : ConfirmAllStopped;
            return WhenReady(p, x => BoolOf(x, "_config", "Enabled"), note);
        }

        // a row of one part: as it is while the part is ready. Otherwise (after the same 5-second rule as WhenReady) the part's
        // own box is locked and shown off with a note by the state code, and the settings under it are locked as they are.
        private static Binding ConfirmPart(IPlugin p, string part, Binding b, bool partBox)
        {
            var ready = FlagOf(p, "_" + part + "Ready") ?? throw new MissingMemberException2($"_{part}Ready");
            if (ready) return b;
            string state = ConfirmStateOf(p, part);
            if (state == "loading" || Young(p)) throw new NotReadyException($"_{part}Ready is false, state {state ?? "unknown"} (startup may not have finished yet)");
            if (!partBox) { b.Locked = true; return b; }
            return new Binding
            {
                Get = () => 0f,
                Set = v => { },
                Allowed = v => false,
                Locked = true,
                Note = state switch
                {
                    // the same for all three parts: said once, under the master switch
                    "off-at-load" or "not-421810" => null,
                    "reloaded" => ConfirmReloaded,
                    _ => ConfirmPartStopped,
                },
            };
        }

        // ---------- MeldTicket40 ----------
        // turns its takeover off for the rest of the session by itself when a function it calls was changed after load
        // (private volatile bool _codeChanged) or the update ran on another thread (_threadBlocked); read live. The box part
        // has its own flag too (_boxCodeChanged).
        private static readonly Txt MeldStoppedNote =
            T("Stopped by its own safety check, maybe because of another mod. Restart the game to use it again.",
              "自分の安全のための確かめで止まりました。ほかの MOD のせいかもしれません。ゲームを起動し直すと、また使えます。");

        private static Func<bool> MeldStopped(IPlugin p) =>
            AnyOf(LiveFlag(p, "_codeChanged", false), LiveFlag(p, "_threadBlocked", false));

        private static Binding MeldStops(IPlugin p, Binding b) => RefuseOnWhile(b, MeldStopped(p), () => MeldStoppedNote);

        // ---------- SlingerAutoLoad ----------
        // state in _store.Value.Enabled, switched only through its own private SetEnabled(bool on, string by), which also
        // saves its json. One row per ammo type through GetTypeAllowed(int) / SetTypeAllowed(int, bool, string) and the two
        // distances through GetRangeSetting(string) / SetRangeSetting(string, float, string), which save its json too.
        // Type 99 = every type not in its own list of known types. Dung, Flash and Screamer Pods are not listed: they are
        // loaded from the pouch only and never lie on the ground (they keep the setting in SlingerAutoLoad.json).
        private static readonly (int t, string en, string ja)[] SlingerTypes =
        {
            (0, "Stone", "石ころ"), (1, "Redpit", "ツブテの実"), (2, "Brightmoss", "ヒカリゴケ"), (3, "Scatternut", "はじけクルミ"),
            (9, "Torch Pod", "スリンガー松明弾"), (14, "Bomb Pod", "スリンガー爆発弾"), (15, "Piercing Pod", "スリンガー貫通弾"),
            (16, "Thorn Pod", "スリンガー着撃弾"), (17, "Dragon Pod", "スリンガー滅龍弾"), (26, "Crystalburst", "ハジケ結晶"),
            (27, "Puddle Pod", "スリンガー水流弾"), (99, "Other", "そのほか"),
        };

        private static Row[] SlingerTypeRows() =>
            SlingerTypes.Select(x => Box($"SlingerAutoLoad.Type{x.t}", T(x.en, x.ja), null, true, p => SlingerType(p, x.t), store: false)).ToArray();

        private static Binding SlingerRange(IPlugin p, string name)
        {
            var get = FindMethod(p.GetType(), "GetRangeSetting", new[] { typeof(string) })
                      ?? throw new MissingMemberException2("GetRangeSetting(string)");
            var set = FindMethod(p.GetType(), "SetRangeSetting", new[] { typeof(string), typeof(float), typeof(string) })
                      ?? throw new MissingMemberException2("SetRangeSetting(string, float, string)");
            if (get.ReturnType != typeof(float)) throw new MissingMemberException2("GetRangeSetting does not return float");
            return new Binding
            {
                Get = () => { float v = (float)get.Invoke(p, new object[] { name }); if (float.IsNaN(v)) throw new NotReadyException("config not ready"); return v; },
                Set = v => set.Invoke(p, new object[] { name, v, "ModMenu" }),
                SavesItself = true,
            };
        }

        private static Binding SlingerType(IPlugin p, int t)
        {
            var get = FindMethod(p.GetType(), "GetTypeAllowed", new[] { typeof(int) })
                      ?? throw new MissingMemberException2("GetTypeAllowed(int)");
            var set = FindMethod(p.GetType(), "SetTypeAllowed", new[] { typeof(int), typeof(bool), typeof(string) })
                      ?? throw new MissingMemberException2("SetTypeAllowed(int, bool, string)");
            if (get.ReturnType != typeof(bool)) throw new MissingMemberException2("GetTypeAllowed does not return bool");
            return new Binding
            {
                Get = () => (bool)get.Invoke(p, new object[] { t }) ? 1f : 0f,
                Set = v => set.Invoke(p, new object[] { t, v > 0.5f, "ModMenu" }),
                SavesItself = true,
            };
        }

        private static Binding StoreSetEnabled(IPlugin p)
        {
            var setEnabled = FindMethod(p.GetType(), "SetEnabled", new[] { typeof(bool), typeof(string) })
                             ?? throw new MissingMemberException2("SetEnabled(bool, string)");
            var store = Holder(p, "_store");
            var s = store() ?? throw new NotReadyException("_store is null");
            var valueProp = FindProp(s.GetType(), "Value") ?? throw new MissingMemberException2("_store.Value");
            Func<object> cfg = () => { var x = store(); return x == null ? null : valueProp.GetValue(x); };
            var c = cfg() ?? throw new NotReadyException("_store.Value is null");
            var enabled = Typed(c, "_store.Value", "Enabled", typeof(bool));
            // its SetEnabled refuses "on" while its startup check of the game functions failed (private bool _fnOk false,
            // set in OnLoad); "off" is still stored
            bool fnOk = FlagOf(p, "_fnOk") != false;
            if (!fnOk && Young(p)) throw new NotReadyException("_fnOk is false (startup check may not have finished yet)");
            return new Binding
            {
                Get = () => { var x = cfg(); return x != null && (bool)enabled.Get(x) ? 1f : 0f; },
                Set = v => setEnabled.Invoke(p, new object[] { v > 0.5f, "ModMenu" }),
                SavesItself = true,
                Allowed = v => v < 0.5f || fnOk,
                Note = fnOk ? null : SlingerCannotStart,
            };
        }

        private static readonly Txt SlingerCannotStart =
            T("It could not start this time, so it cannot be turned on. SharpPluginLoader's log says why.",
              "今回の起動では動けないので、入れられません。わけは SharpPluginLoader の記録に出ています。");

        // ---------- SteamAutoPress ----------
        // keeps Enabled in private Config _config and switches it through its own private SetEnabled(bool on, string by), the
        // same path as its toggle key (log line, a fresh run state, "on" refused when its start checks failed). It never
        // saves Enabled to its json and turns itself off often (leaving the Steamworks, the fuel rule, ...). The
        // row is used with store: false: kept in ModMenuSettings.json, "on" would be applied again about 3 s after the next launch
        // and start pressing by itself. When its start checks failed (private bool _ready false) the row is locked.
        private static readonly Txt SteamNotReady =
            T("Its startup check failed, so it cannot be used. SharpPluginLoader's log says why.",
              "起動のときの確かめで、使えないと分かりました。わけは SharpPluginLoader の記録に出ています。");

        private static Binding SteamAutoPressSwitch(IPlugin p)
        {
            var set = FindMethod(p.GetType(), "SetEnabled", new[] { typeof(bool), typeof(string) })
                      ?? throw new MissingMemberException2("SetEnabled(bool, string)");
            var h = Holder(p, "_config");
            var o = h() ?? throw new NotReadyException("_config is null");
            var en = Typed(o, "_config", "Enabled", typeof(bool));
            bool ready = FlagOf(p, "_ready") != false;
            if (!ready && Young(p)) throw new NotReadyException("_ready is false (startup check may not have finished yet)");
            return new Binding
            {
                Get = () => { var x = h(); return x != null && (bool)en.Get(x) ? 1f : 0f; },
                Set = v => set.Invoke(p, new object[] { v > 0.5f, "ModMenu" }),
                Allowed = v => v < 0.5f || ready,
                Locked = !ready,
                Note = ready ? null : SteamNotReady,
            };
        }

        // the one "Fast" box: on while all of these are on; switching it sets them all. A part whose startup check failed
        // is not used by SteamAutoPress anyway; a note says so. (It is one row, not a Group: this id is what is saved.)
        private static readonly string[] SteamFastNames = { "SkipResults", "FastWaits", "FastJackpot", "FastEvents", "FastResult", "FastPopups", "FastTalk" };
        private static readonly string[] SteamFastChecks = { "_skipOk", "_waitsOk", "_jackpotOk", "_eventsOk", "_resultOk", "_fastPopupsOk", "_talkOk" };
        private static readonly Txt PartOnly =
            T("A part of this cannot be used now. The rest works.", "この一部は、いまは使えません。残りは働きます。");

        private static Binding SteamFastAll(IPlugin p)
        {
            var parts = SteamFastNames.Select(n => BoolOf(p, "_config", n)).ToArray();
            var b = CheckedBy(p, "_ready", new Binding
            {
                // 0.5 = some on, some off: a filled square, and a saved value is still applied to all of them
                Get = () => { int on = parts.Count(x => x.Get() > 0.5f); return on == parts.Length ? 1f : on == 0 ? 0f : 0.5f; },
                Set = v => { foreach (var x in parts) x.Set(v); },
            });
            if (!b.Locked)
            {
                var prev = b.NoteNow;
                b.NoteNow = () => prev?.Invoke() ?? (SteamFastChecks.Any(f => FlagOf(p, f) == false) ? PartOnly : null);
            }
            return b;
        }

        // ---------- DrawLimitRaise ----------
        // raises the draw list limit once, in OnPreMain, before the game builds its lists; that cannot be undone or done
        // again while the game runs, and this menu never writes game memory. So its row only shows the state, locked: on =
        // raised in this session by this instance (private bool _patched). _entries (int) is the size it used; _notPatched
        // (string) the reason it did not. After a reload of the DLL while the game runs, the new instance has _patched false
        // and _notPatched "OnPreMain did not run in this load; ..." while the raised lists stay until the game closes.
        private static readonly Txt DrawRaisedN = T("Working. The limit is {0} now.", "働いています。いまの上限は {0} です。");
        private static readonly Txt DrawRaised = T("Working.", "働いています。");
        private static readonly Txt DrawReloaded =
            T("It was loaded again while the game was running. If it worked before, it still does.", "ゲームの途中で読み込み直されました。その前に働いていれば、いまも働いています。");
        private static readonly Txt DrawNotRaised =
            T("Not working this time. SharpPluginLoader's log says why.", "今回は働いていません。わけは SharpPluginLoader の記録に出ています。");

        private static Binding DrawLimitState(IPlugin p)
        {
            var t = p.GetType();
            var pf = FindField(t, "_patched") ?? throw new MissingMemberException2("_patched");
            if (pf.FieldType != typeof(bool)) throw new MissingMemberException2("_patched is not bool");
            object target = pf.IsStatic ? null : p;
            bool patched = (bool)pf.GetValue(target);
            var nf = FindField(t, "_entries");
            int? n = nf != null && nf.FieldType == typeof(int) ? (int)nf.GetValue(nf.IsStatic ? null : p) : null;
            var wf = FindField(t, "_notPatched");
            string why = wf != null && wf.FieldType == typeof(string) ? wf.GetValue(wf.IsStatic ? null : p) as string : null;
            // after a reload while the game runs the state is not known, but the lists raised at startup stay until the game
            // closes, so the row shows on rather than off in that case
            bool reloaded = !patched && why != null && why.StartsWith("OnPreMain did not run", StringComparison.Ordinal);
            Txt note = patched ? (n.HasValue ? DrawRaisedN.With(n.Value) : DrawRaised)
                     : reloaded ? DrawReloaded
                     : DrawNotRaised;
            return new Binding
            {
                Get = () => reloaded || (bool)pf.GetValue(target) ? 1f : 0f,
                Set = v => { },
                Allowed = v => false,
                Locked = true,
                Note = note,
                Calm = patched,
            };
        }

        // ---------- Mutually Multiplying Mega Barrels ----------
        // Its hooks act only while private static volatile int _modReady is 1 (set at the end of its load checks; set to 0 by
        // a load check that failed, by Enabled = false at load, or by a safety stop later in the game start). _modOffWhy
        // (string) says why; the window only tells apart whether it was switched off or stopped itself. While _modReady is not 1, Enabled does nothing: the main switch is locked and shown off with a
        // note, and the other rows are locked. _modReady is read again whenever a row is read or set: after a stop later in
        // the start, "on" is refused and a note says it stopped (off is always allowed). A missing _modReady means no lock.
        private static readonly Txt BarrelsOffAtLoad =
            T("It was off when the game started. To use it, set Enabled to true in its settings file and restart the game.",
              "起動のときに切れていました。使うときは、この MOD の設定ファイルの Enabled を true にして、起動し直してください。");
        private static readonly Txt BarrelsOff =
            T("Not working this time. SharpPluginLoader's log says why.", "今回は働いていません。わけは SharpPluginLoader の記録に出ています。");
        private static readonly Txt BarrelsStopped =
            T("It stopped itself. Restart the game to use it again. SharpPluginLoader's log says why.",
              "自分で止まりました。ゲームを起動し直すと、また使えます。わけは SharpPluginLoader の記録に出ています。");

        private static Binding BarrelsReady(IPlugin p, Binding b, bool mainSwitch)
        {
            var rf = FindField(p.GetType(), "_modReady");
            if (rf == null || rf.FieldType != typeof(int)) return b;
            object target = rf.IsStatic ? null : p;
            var wf = FindField(p.GetType(), "_modOffWhy");
            object wTarget = wf != null && wf.IsStatic ? null : p;
            bool Ready() { try { return (int)rf.GetValue(target) == 1; } catch { return false; } }
            string Why()
            {
                try { return wf != null && wf.FieldType == typeof(string) ? (wf.GetValue(wTarget) as string ?? "").Trim() : ""; }
                catch { return ""; }
            }
            if (!Ready())
            {
                if (Young(p)) throw new NotReadyException("_modReady is not 1 (startup checks may not have finished yet)");
                if (!mainSwitch) { b.Locked = true; b.Again = Ready; return b; }
                return new Binding
                {
                    Get = () => 0f,
                    Set = v => { },
                    Allowed = v => false,
                    Locked = true,
                    Note = Why() == "Enabled is false" ? BarrelsOffAtLoad : BarrelsOff,
                    Again = Ready,
                };
            }
            var chainOff = mainSwitch ? ChainOffForStart(p) : null;
            var allowed = b.Allowed;
            b.Allowed = v => (v < 0.5f || (Ready() && chainOff?.Invoke() != true)) && (allowed == null || allowed(v));
            if (mainSwitch)
            {
                b.StoppedNow = () => !Ready() || chainOff?.Invoke() == true;
                b.NoteNow = () => b.StoppedNow() ? BarrelsStopped : null;
            }
            return b;
        }

        // Besides _modReady, its chain (private ChainLoop _chain) can be switched off for the rest of the game start by a
        // safety check: public property Off (enum OffClass: None, ForQuest, ForStart) is ForStart. "On" does nothing then
        // (ForQuest clears itself at the next quest, so it is not shown). Read live on every call. When _chain, Off or OffClass is
        // not as described, no check is made.
        private static Func<bool> ChainOffForStart(IPlugin p)
        {
            var cf = FindField(p.GetType(), "_chain");
            if (cf == null) return null;
            var offP = FindProp(cf.FieldType, "Off");
            if (offP == null || !offP.PropertyType.IsEnum || !Enum.GetNames(offP.PropertyType).Contains("ForStart")) return null;
            object forStart = Enum.Parse(offP.PropertyType, "ForStart");
            object target = cf.IsStatic ? null : p;
            return () =>
            {
                try { return cf.GetValue(target) is { } c && Equals(offP.GetValue(c), forStart); }
                catch { return false; }
            };
        }
    }
}
