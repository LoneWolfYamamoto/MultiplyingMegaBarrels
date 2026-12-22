# Mutually Multiplying Mega Barrels (MultiplyingMegaBarrels) 1.2.0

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
- Only Mega Barrel Bombs you placed yourself start a chain. Barrels placed by other hunters do not.
- Barrels left standing after a chain start a new chain when they blow up, for example when you shoot them or a monster touches them.
- The settings file is read once at game start, so an edit to it takes effect at the next game start. `Enabled` is read then: with `false`, nothing runs in that game start. To switch the plugin off, set `Enabled` to `false` and restart the game.
- With ModMenu (an in-game menu opened with F5), the chain can also be switched off and on during play, when `Enabled` was `true` at game start. The on/off chosen in ModMenu is kept in `ModMenu.json` and applied again at the next game start. ModMenu is optional.
- In ModMenu, tick the box Clear the leftover barrels now: the barrels this mod made that are still standing disappear without blowing up. Barrels placed by you or other hunters stay. A running chain stops.
- Clearing works only in solo, in a quest or in the Guiding Lands, whatever `SoloOnly` is set to. The box unticks itself.

## Settings

| Setting | Default | Description |
|---|---|---|
| `Name` | `"MultiplyingMegaBarrels"` | Config name used by SharpPluginLoader. Do not change. |
| `Version` | `"1"` | SharpPluginLoader's config-format field, not the mod version. Leave it as it is. |
| `Enabled` | `true` | `false` turns the plugin off for the whole game start (nothing is changed in the game). |
| `SoloOnly` | `false` | `true` makes it work only when you play alone (no other hunter in your session and no other member in the quest). |
| `WriteLog` | `false` | `true` writes a detailed log to `nativePC\plugins\CSharp\MultiplyingMegaBarrels\logs\` (a new file at each game start). `false` creates no file or folder. |
| `ShowStatus` | `false` | `true` shows the state of the chain in one line in the top left corner during quests and in the Guiding Lands. |

`ClearNow` is set only by ModMenu (its clear box) and is never saved in `MultiplyingMegaBarrels.json`.

## Multiplayer

It also works online. The blasts deal heavy damage to monsters, which gives you an advantage. To use it only when you play alone, set `SoloOnly` to `true`.

## Known issues

- A few barrels may be left standing after a chain. With ModMenu, you can clear them in solo (see Usage).
- In multiplayer the chain tends to stop sooner than in solo. This is being improved.
- If another mod has changed the same part of the game's code, this plugin stays off (the reason is written to the SharpPluginLoader log).
- If the config file cannot be read (for example because of a typing error), the plugin stays off in that game start.

## Works well with

- **ModMenu** (an in-game menu opened with F5): switch the chain on or off during play (when `Enabled` was `true` at game start). With 1.2.0 or later, you can also clear the leftover barrels with one tick box. It clears only the barrels the mod made, not the ones you placed, and only when you play alone, in a quest or in the Guiding Lands.

## Uninstallation

Close the game and delete the folder `nativePC\plugins\CSharp\MultiplyingMegaBarrels`.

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

導入するだけで動きます。キー操作はありません。大タル爆弾G を置いて、爆発させてください。

- 連鎖を始めるのは、自分で置いた大タル爆弾G だけです。ほかのハンターが置いたタルからは始まりません。
- 連鎖のあとに立ったまま残ったタルは、撃ったりモンスターが触れたりして爆発すると、そこからまた連鎖が始まります。
- `Enabled` はゲームの起動時に読みます。起動時に `false` なら、その起動の間は何も動きません。止めるときは `Enabled` を `false` にして、ゲームを起動し直します。
- ModMenu（F5 で開く MOD 切り替えメニュー）を一緒に入れると、起動時に `Enabled` が `true` なら、ゲームの途中でも連鎖をオン/オフできます。ModMenu で切り替えたオン/オフは `ModMenu.json` に残り、次の起動でも効きます。ModMenu は必須ではありません。
- ModMenu の消す項目（残った大タル爆弾G をいま消す）にチェックを入れると、この MOD が出したタルのうち、立ったまま残っているものが爆発せずに消えます。自分やほかのハンターが置いたタルは消えません。続いている連鎖は止まります。
- 消せるのは、ソロでクエスト中か導きの地にいるときだけです（`SoloOnly` の設定に関係なく）。チェックは自動で外れます。設定ファイルには保存されません。

### 主な設定

- `Enabled`（初期値 `true`）：連鎖のオン/オフです。ゲームの起動時に読みます。
- `SoloOnly`（初期値 `false`）：`true` にすると、ソロのときだけ動きます。
- `ShowStatus`（初期値 `false`）：`true` にすると、クエスト中と導きの地で、画面の左上へ連鎖の状態を 1 行出します。
- `WriteLog`（初期値 `false`）：`true` にすると、ログファイルを書きます。

全設定は上の英語の Settings の表にあります。

### マルチプレイ

- オンラインでも動きます。爆発はモンスターに大きなダメージを与えるので、有利になります。
- ソロのときだけ動かすときは、`SoloOnly` を `true` にします。

### 注意点

- 連鎖のあと、タルがいくつか立ったまま残ることがあります。ModMenu を入れていれば、ソロのときに消せます（使い方を参照）。
- マルチプレイでは、ソロより連鎖が短く止まりやすくなります。現在改善中です。

### おすすめの組み合わせ

- ModMenu（F5 で開く MOD 切り替えメニュー）：起動時に `Enabled` が `true` なら、ゲームの途中で連鎖をオン/オフできます。1.2.0 以降は、残った大タル爆弾G をチェック 1 つで消せます。消すのは MOD が出したタルだけで（自分で置いたタルは消しません）、ソロでクエスト中か導きの地にいるときだけです。

### クレジット

- SharpPluginLoader（Fexty、MIT License）：https://github.com/Fexty12573/SharpPluginLoader

### 必要なもの

- Monster Hunter: World: Iceborne（PC / Steam）ver. 15.23（build 421810）
- SharpPluginLoader 2.0.0（https://github.com/Fexty12573/SharpPluginLoader）と .NET 8 ランタイム。ほかの版では一部の機能が止まることがあります。

### 導入

- SharpPluginLoader 2.0.0 を先に導入します。
- zip をゲームフォルダ（`MonsterHunterWorld.exe` のある場所）に展開し、`nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.dll` の位置に置かれるようにします。
- 設定ファイル `nativePC\plugins\CSharp\MultiplyingMegaBarrels\MultiplyingMegaBarrels.json` は初回起動時に作られます。編集はゲームを閉じてから行ってください。

### 削除

- ゲームを閉じて `nativePC\plugins\CSharp\MultiplyingMegaBarrels` フォルダを削除します。

### 注意

- 非公式の MOD です。Capcom および Nexus Mods とは関係ありません。Monster Hunter は株式会社カプコンの商標です。
- ゲームの実行中にメモリ上の値を読み書きします。セーブデータのバックアップを取り、自己責任でお使いください。
- 無保証です。使用によって生じた損害について、作者は責任を負いません。

### ライセンス

- MIT License（Copyright (c) 2026 LoneWolfYamamoto）。ソース：https://github.com/LoneWolfYamamoto/MultiplyingMegaBarrels
