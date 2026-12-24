# Mutually Multiplying Mega Barrels (MultiplyingMegaBarrels) 1.2.2

Mutually Multiplying Explosive Tags, the dirty jutsu invented by the Second Hokage. When a Mega Barrel Bomb you placed blows up, the next Mega Barrel Bombs fly in from all sides, and the blasts keep going as long as they keep hitting the monster.

## What it does

- When a Mega Barrel Bomb you placed blows up, new Mega Barrel Bombs fly in to that spot two at a time, on curved arcs from all sides, starting 8 to 20 metres away. It does not matter what set it off (slinger, weapon, a monster's attack or another barrel's blast).
- Each barrel that flies in is caught in the blast before it, blows up and calls the next ones. As long as the blasts keep hitting the monster, it goes on with no limit on the count. The blasts multiply and never stop: a truly dirty jutsu.
- The spot slowly moves towards the nearest large monster.
- No items are used up. You only place the first one.
- It works in quests and in the Guiding Lands.
- The chain stops when the blasts keep missing the monster, when the chain of blasts breaks, or when the quest ends or you leave the Guiding Lands.

## Requirements

- Monster Hunter: World: Iceborne (PC / Steam), game version 15.23 (build 421810).
- SharpPluginLoader 2.0.0 (https://github.com/Fexty12573/SharpPluginLoader) and the .NET 8 runtime. With another version of SharpPluginLoader some features may switch themselves off.

## Installation

1. Install SharpPluginLoader 2.0.0 first.
2. Extract the zip into the game folder (the folder that contains `MonsterHunterWorld.exe`), so that `nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.dll` exists.
3. The config file `nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.json` is created on the first start. Edit it while the game is closed.

## Usage

- It works as soon as it is installed. No key is needed. Place a Mega Barrel Bomb and set it off.
- Only your own Mega Barrel Bombs start a chain. Barrels of other hunters do not.
- Barrels left standing after a chain start a new chain when they blow up, for example when you shoot them or a monster touches them.
- The settings file is read once at game start, so an edit to it takes effect at the next game start. `Enabled` is read then: with `false`, nothing runs in that game start. To switch the plugin off, set `Enabled` to `false` and restart the game.
- `F5` opens the settings menu: switch the chain off and on during play (when `Enabled` was `true` at game start). The choice also applies at the next game start.
- To clear leftover barrels, press the button Clear leftover barrels in the `F5` menu: the barrels this mod made that are still standing disappear without blowing up. Barrels placed by you or other hunters stay. A running chain stops.
- Clearing works in quests and in the Guiding Lands, in multiplayer too.

## Settings

| Setting | Default | Description |
|---|---|---|
| `Name` | `"MultiplyingMegaBarrels"` | Config name used by SharpPluginLoader. Do not change. |
| `Version` | `"1"` | SharpPluginLoader's config-format field, not the mod version. Leave it as it is. |
| `Enabled` | `true` | `false` turns the plugin off for the whole game start (nothing is changed in the game). |
| `WriteLog` | `false` | `true` writes a detailed log to `nativePC\plugins\CSharp\MultiplyingMegaBarrels\logs\` (a new file at each game start). `false` creates no file or folder. |
| `ShowStatus` | `false` | `true` shows the state of the chain in one line in the top left corner during quests and in the Guiding Lands. |

`ClearNow` is set only by the button in the `F5` menu and is never saved in `MultiplyingMegaBarrels.json`.

## Settings menu (F5)

- Press `F5` in the game to open the settings menu. It is built into this mod, so there is nothing else to download.
- The menu lists all SharpPluginLoader mods you have installed. Most mods by LoneWolfYamamoto can be switched on and off and set up there while you play.
- With several of these mods installed, there is still only one menu.
- The menu starts in English and can be switched to Japanese. The language also applies to the settings screens of the mods. Its key (`MenuKey`), its language and the values you change are kept in `nativePC\plugins\CSharp\ModMenuSettings\ModMenuSettings.json`. Mods with a settings screen of their own keep their settings in their own json file.
- A value you changed in the menu is used again at the next start, even if you edit the mod's config file. To change it, use the menu again, or delete `ModMenuSettings.json` while the game is closed.

## Multiplayer

- It also works online. The blasts deal heavy damage to monsters, which gives you an advantage.
- On the screen of a hunter who joined in the middle of the quest, some of the barrels that were cleared or disappeared by themselves may stay.

## Known issues

- A few barrels may be left standing after a chain. When there are more than 4, the others soon disappear by themselves without blowing up, so that the next chain has room. You can clear the last ones in the `F5` menu (see Usage).
- In multiplayer the chain tends to stop sooner than in solo. This is being improved.
- If another mod has changed the same part of the game's code, this plugin stays off (the reason is written to the SharpPluginLoader log).
- If the config file cannot be read (for example because of a typing error), the plugin stays off in that game start.

## Uninstallation

Close the game and delete the folder `nativePC\plugins\CSharp\MultiplyingMegaBarrels`. When you have removed all mods by LoneWolfYamamoto, you can delete the folder `ModMenuSettings` too.

## Disclaimer

- This is an unofficial mod. It is not affiliated with Capcom or Nexus Mods. Monster Hunter is a trademark of Capcom Co., Ltd.
- The mod reads and writes values in the game's memory while the game runs. Back up your save data and use it at your own risk.
- The software is provided "as is", without warranty of any kind (see `LICENSE`). The author is not responsible for any damage resulting from its use.

## Credits

- SharpPluginLoader by Fexty (MIT License): https://github.com/Fexty12573/SharpPluginLoader

## Building from source

1. Install the .NET 8 SDK.
2. Copy `SharpPluginLoader.Core.dll` from `<game>\nativePC\plugins\CSharp\Loader\` into a folder named `ref` next to `MultiplyingMegaBarrels.csproj` (or pass the folder with `-p:SplRefDir=<folder>/`).
3. Run `dotnet build -c Release`. The plugin is written to `bin\Release\net8.0\MultiplyingMegaBarrels.dll`.

## License

MIT License, Copyright (c) 2026 LoneWolfYamamoto. See `LICENSE` (`LICENSE.txt` in the zip).

Source: https://github.com/LoneWolfYamamoto/MultiplyingMegaBarrels

## 日本語

**互乗起爆大タル爆弾**

互乗起爆札、二代目火影が編み出した卑劣な術。置いた大タル爆弾Gが爆発すると、次の大タル爆弾Gが四方から飛んできて、モンスターに当たり続けるかぎり爆発が続きます。

### 概要

- 自分で置いた大タル爆弾Gが爆発すると、その場所へ新しい大タル爆弾Gが 2 個ずつ、8〜20 m 先の四方から弧を描いて飛んできます。爆発させた方法は問いません（スリンガー、武器、モンスターの攻撃、ほかのタルの爆発）。
- 飛んできたタルは前の爆発に巻き込まれて爆発し、また次のタルを呼びます。爆発がモンスターに当たり続けるかぎり、数の上限なく続きます。爆発が増えて増えて止まらない、卑劣な術です。
- 爆発の場所は、近くの大型モンスターのほうへ少しずつ寄っていきます。
- アイテムは減りません。置くのは最初の 1 個だけです。
- クエストと導きの地で動きます。
- 連鎖が止まるのは、爆発が続けて外れたとき、爆発の連鎖が途切れたとき、クエストが終わったとき、導きの地を出たときです。

### 使い方

導入するだけで動きます。キー操作は要りません。大タル爆弾G を置いて、爆発させてください。

- 連鎖を始めるのは、自分の大タル爆弾G だけです。ほかのハンターのタルからは始まりません。
- 連鎖のあとに立ったまま残ったタルは、撃ったりモンスターが触れたりして爆発すると、そこからまた連鎖が始まります。
- `Enabled` はゲームの起動時に読みます。起動時に `false` なら、その起動の間は何も動きません。止めるときは `Enabled` を `false` にして、ゲームを起動し直します。
- `F5` の設定メニュー：起動時に `Enabled` が `true` なら、ゲームの途中で連鎖をオン/オフできます。切り替えたオン/オフは次の起動でも効きます。
- 残ったタルを消すには、`F5` のメニューのボタン（残った大タル爆弾G を消す）を押します。この MOD が出したタルのうち、立ったまま残っているものが爆発せずに消えます。自分やほかのハンターが置いたタルは消えません。続いている連鎖は止まります。
- 消せるのは、クエスト中か導きの地にいるときです。マルチプレイでも使えます。

### 主な設定

- `Enabled`（初期値 `true`）：連鎖のオン/オフです。ゲームの起動時に読みます。
- `ShowStatus`（初期値 `false`）：`true` にすると、クエスト中と導きの地で、画面の左上へ連鎖の状態を 1 行出します。
- `WriteLog`（初期値 `false`）：`true` にすると、ログファイルを書きます。

全設定は上の英語の Settings の表にあります。

### マルチプレイ

- オンラインでも動きます。爆発はモンスターに大きなダメージを与えるので、有利になります。
- クエストの途中から参加した人の画面には、消したタルや自動で消えたタルがいくつか残ることがあります。

### 注意点

- 連鎖のあと、タルがいくつか立ったまま残ることがあります。4 個より多い分は、次の連鎖の空きを作るため、まもなく爆発せずに自動で消えます。残りは `F5` のメニューで消せます（使い方を参照）。
- マルチプレイでは、ソロより連鎖が短く止まりやすくなります。現在改善中です。

### クレジット

- SharpPluginLoader（Fexty、MIT License）：https://github.com/Fexty12573/SharpPluginLoader

### 必要なもの

- Monster Hunter: World: Iceborne（PC / Steam）ver. 15.23（build 421810）
- SharpPluginLoader 2.0.0（https://github.com/Fexty12573/SharpPluginLoader）と .NET 8 ランタイム。ほかの版では一部の機能が止まることがあります。

### 導入

- SharpPluginLoader 2.0.0 を先に導入します。
- zip をゲームフォルダ（`MonsterHunterWorld.exe` のある場所）に展開し、`nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.dll` の位置に置かれるようにします。
- 設定ファイル `nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.json` は初回起動時に作られます。編集はゲームを閉じてから行ってください。

### 設定メニュー（F5）

- ゲーム中に `F5` を押すと、設定メニューが開きます。この MOD に入っているので、ほかに導入するものはありません。
- メニューには、導入している SharpPluginLoader の MOD がすべて並びます。LoneWolfYamamoto の MOD は、ほとんどがゲーム中にオン/オフと設定を変えられます。
- この作者の MOD を複数入れていても、メニューは 1 つだけです。
- 初めは英語で、画面の上で日本語に切り替えられます。各 MOD の設定画面も同じ言語になります。メニューのキー（`MenuKey`）、言語、変えた値は `nativePC\plugins\CSharp\ModMenuSettings\ModMenuSettings.json` に残ります。自分の設定画面を持つ MOD の設定は、その MOD の json に残ります。
- メニューで変えた値は、MOD の設定ファイルを書き換えても、次の起動でまた使われます。変えるときはメニューで変え直すか、ゲームを閉じて `ModMenuSettings.json` を削除してください。

### 削除

- ゲームを閉じて `nativePC\plugins\CSharp\MultiplyingMegaBarrels` フォルダを削除します。
- この作者の MOD をすべて削除したら、`ModMenuSettings` フォルダも削除できます。

### 注意

- 非公式の MOD です。Capcom および Nexus Mods とは関係ありません。Monster Hunter は株式会社カプコンの商標です。
- ゲームの実行中にメモリ上の値を読み書きします。セーブデータのバックアップを取り、自己責任でお使いください。
- 無保証です。使用によって生じた損害について、作者は責任を負いません。

### ライセンス

- MIT License（Copyright (c) 2026 LoneWolfYamamoto）。ソース：https://github.com/LoneWolfYamamoto/MultiplyingMegaBarrels
