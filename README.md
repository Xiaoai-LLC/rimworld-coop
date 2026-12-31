# RimCoop（开发版）

多名玩家共管一个殖民地（连主机最多 8 人），只支持 RimWorld 1.7。只有主机计算游戏；加入者那边是主机画面的实时副本，操作发给主机，由主机用游戏自己的代码执行。不存在各台电脑各算各的，也就没有两边算出不同结果的问题。

## 编译和安装
仓库里只有源码，没有编译好的 DLL，**直接把仓库下载下来放进游戏是用不了的**，要先编译。只在 Windows 上编译和运行过。

需要：
- RimWorld 1.7（Steam 版）
- 在 Steam 创意工坊订阅 [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)，等它下载完
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（要 SDK，不是 Runtime）
- Git（没有的话，用页面上的 Code → Download ZIP 下载并解压也行）

在 PowerShell 里：

```powershell
git clone https://github.com/Xiaoai-LLC/rimworld-coop.git
```
```powershell
cd rimworld-coop
```
```powershell
dotnet build Source/RimCoop -c Release -p:RimWorldDir="C:\Program Files (x86)\Steam\steamapps\common\RimWorld"
```

把最后一条里的路径换成自己的游戏文件夹（Steam 里右键 RimWorld → 管理 → 浏览本地文件），末尾不要加 `\`。也可以改 `Source/Local.props` 里的路径，以后就不用每次写。有警告没关系，最后是 0 个错误就行。

- 上千个错误，提示找不到 `Verse`、`RimWorld`、`Thing`、`Pawn`：游戏路径不对。
- 提示找不到 `HarmonyLib`、`HarmonyPatch`：Harmony 没订阅或没下载完；如果它不在同一个 Steam 库里，再加 `-p:HarmonyDir="…\294100\2009463077\1.7\Assemblies"`。

编译结果在 `Mod/Assemblies`（`RimCoop.dll` 和 `LiteNetLib.dll`）。然后把整个 `Mod` 文件夹复制到游戏的 `Mods` 文件夹里，改名为 `RimCoop`，也就是要有 `RimWorld\Mods\RimCoop\About\About.xml` 这个文件。

**一起玩的人请用同一份编译好的 `Mod` 文件夹**：一个人编译，发给其他人。加入时会逐个核对每个模组（包括 RimCoop 自己）是不是同一份程序，各自编译出来的不算同一份。更新时也一起换。

## 试玩
1. 所有人都在 Mod 配置里启用 Harmony 和 RimCoop，游戏版本、DLC、模组列表和顺序要完全一致。不一致时加入者会看到一个窗口，列出缺哪个、多哪个、哪个版本不同；主机用的模组都装了的话，可以一键换成和主机一样的列表。
2. 主机载入或新开殖民地，打开游戏内菜单 →「多人联机」→ 填自己的名字 →「让其他玩家加入这个殖民地」。窗口里会列出本机地址。
3. 其他人在主菜单 →「多人联机」，填名字和主机地址（例如 192.168.1.20:27100）→「加入」。
4. 游戏进行中随时可以有人加入或离开，其他人不用重新载入，只会停顿一下：新殖民地不到一秒，后期大存档约两秒，和自动存档差不多。加入者要等存档传完并载入，「多人联机」窗口里能看到传了多少。

跨网络时，主机要转发 UDP 27100，或大家使用同一个虚拟局域网。请先备份存档。

## 看见彼此的鼠标
- 每位玩家有一种固定的颜色（共 8 种）。别人的鼠标以这种颜色的箭头显示在地图和世界地图上，旁边写着名字。
- 对方的鼠标停在窗口上或切到别的程序时，箭头留在原地并变淡；在另一张地图上时不显示。
- 「多人联机」窗口里有带颜色的玩家名单，点一下名字，镜头就跳到那位玩家正在看的地方。

## 加入者能做什么
原则上，界面里能点的都能用，效果和主机自己点一样：
- 调速与暂停、征召、移动、右键菜单、底部的所有操作按钮、所有框选命令
- 工作优先级、作息、着装/食物/药物/阅读方案、活动区、动物与机械体
- 工作台清单、储存设置、手术、囚犯与奴隶、床位与归属
- 研究、任务、信件、通讯台、交易、皇家许可、仪式、信条
- 世界地图：组建、拆分、合并、移动远行队，运输舱，穿梭机，定居，重力船

几个人同时操作时，按主机收到的先后执行。两个人抢同一件事（同一名殖民者出发、装同一艘穿梭机、买同一件商品、给聚落命名）时先到的算数，后到的会看到提示，并拿到刷新后的清单。几乎同时发出同一个操作也一样：只执行一次，不会付两次钱、丢两份货。其他模组的按钮和对话框也按这个办法处理。例外是开关类按钮，两个人同一瞬间都按，就等于开了又关。任何一方打开会暂停游戏的窗口，所有人都会暂停。

## 只有主机能做的
- 存档、读档（加入者不能保存；断线后重新加入即可，进度在主机那里）
- 开发者模式
- 结局之后选新殖民者、「群星之核」重新开局这类会换掉整个殖民地的窗口

## 和其他模组一起用
只支持标明兼容 1.7 的模组。不需要给每个模组单独写补丁：启动后第一次联机时，RimCoop 会读一遍所有模组的程序，找出它们的按钮、窗口和框选命令里会改动游戏的那一步，改由主机执行。自动判断不准的地方在 `Source/RimCoop/Lists/mods.tsv` 里逐条更正；模组自己不存进存档、却要显示给玩家看的数值，由 `Lists/upkeep.tsv` 里的规则在加入者那边补上；两个人先后点了同一个对话框、同一项许可时，主机执行前要再核对的条件在 `Lists/conditions.tsv` 里。

拿来测试的是一个创意工坊库里全部 100 个能在 1.7 上运行的模组，同时开启。其中有原版扩展框架（VEF）和它的几个扩展、Humanoid Alien Races、Rimatomics、Rimefeller、Dubs 的几个界面模组、Milira 和它的附属模组、Exosuit、Fortified、Hive Creature Framework、Oberonia Aurea、Elite Raid 等。没在这个名单里的模组通常也能用，但没有试过。

要注意的：
- **模组设置也要一样。** 会增减物品、建筑的设置不同时会拒绝加入；只影响数值的设置不会被发现，一切以主机为准。堆叠上限自动按主机的来，离开后恢复
- 只有主机能用：Character Editor、Ariandel 的 RPG 模式、Milira Imperium 的剧情信件、Fortified 远程导弹到达后的最后瞄准、Exosuit 弹射器的“发射到已有地图”、VEF 前哨站在远行队上的建立和存取物品
- 性能分析类模组（Performance Analyzer）只管自己这台电脑
- 不能和别的联机模组（Multiplayer、RimWorld Together）同时启用，会有提示

## 要多好的网络和电脑
用一个玩了 22 年的后期存档测过（54 名殖民者、约 100 只动物和机械体、两张地图、3 万件物品，存档 68 MB，无模组），主机和加入者在同一台电脑上：
- 加入：要传约 2.4 MB，载入时间和自己读这个存档差不多，约 10 秒。主机按线路实际的快慢来发，正在玩的人不会因此断断续续；上传只有 10 Mbit/s 时，三人同时加入约 6～8 秒传完
- 流量：每名加入者约 40～60 KB/s（0.3～0.5 Mbit/s），主机的上传按人数相加；加入时另算那 2.4 MB
- 主机：每帧多花约 3 毫秒。1 倍到 3 倍速下，帧率和单独玩没有可见差别；6 倍速下这个存档单独玩也会掉帧
- 内存：每人约 2 GB，和单独玩这个存档一样
- 腐烂、充电、倒计时这类一直在走的数字，加入者看到的可能慢一点（腐烂最多慢四分之一天，其他最多慢一小时，都是游戏时间）；选中那件东西后每半秒更新一次

## 已知的不足
- 风力机、水车的叶片在加入者那边不转
- 战斗和环境的画面、声音由主机实时发给加入者。个别模组自己画的少数动画没有，例如 Ariandel 的近战动作和死亡消散画面、Fortified 发射导弹时的烟和碎片
- 大量模组同开时，加入者看到的个别数值、动画可能不如主机及时；没试过的模组里可能有个别按钮在加入者那边没反应
- 地图增减时（例如进入新地图、地图关闭），所有加入者会重新载入一次
- 只在一台电脑上测试过：一局最多同时开五个游戏，用中转程序模拟延迟、丢包和限速，后期大存档也是这样测的。还没有在几台真实电脑之间、互联网上、连续玩几个小时测试过

## 开发
- `sh tools/build.sh` 编译到 `Mod/Assemblies`
- `sh tools/test-all.sh` 同时跑三局：普通、袭击、80 人加袭击；结束时逐字段比对两边
- `sh tools/test-fuzz.sh 秒数 种子...` 每个种子一局，加入者自动把界面上的一切都按一遍（`-coopfuzz`），主机先造一个什么都有的殖民地（`-cooprich`）
- `sh tools/test-many.sh 秒数 种子 人数 [间隔] [最后一人的参数]` 一个主机加几名加入者同时乱按；给了间隔，后面的人就在游戏进行中加入
- `sh tools/test-direct.sh 区域...` 自动玩家很难碰到的命令逐条测试（`Source/RimCoop/Directed.*.cs`）：搭好场景、由加入者点一次、确认主机执行且两边一致。区域有 Machines、Dark、Travel、Letters、People、Works、Ship、Seen、Leave、Both（两人抢同一件事）、Effects（画面和声音）、Sample；和其他模组有关的区域 ModsVanilla、ModsDubs、ModsMilira、ModsAriandel、ModsFortified、ModsHive、ModsLate（晚到一步的操作）、ModsEffects（模组自己的画面）要在前面加 `MODS=文件` 打开这些模组（格式同下面的 `-Mods`）。加 `LAG=60` 模拟单程 60 毫秒的延迟；加 `TWICE=1` 让每个操作都到达两次，等于两个人同时点（游戏自己的开关类用例此时会失败，主机不应有任何报错），`DOUBLE=1` 等于一个人连点两下（开关和“再加一份”这类用例此时会失败），`test-fuzz.sh` 也可以这样用
- `sh tools/test-save.sh 名字 存档 秒数 人数 [间隔] [加入者的参数] [最后一人的参数]` 用现成存档的副本开主机，原存档不会改动；人数为 0 时只跑主机自己，用来对照速度。前面加 `HOST_ARGS=-coopspeed=2` 选游戏速度，加 `FAR="40 0.5 10"` 让加入者隔着单程 40 毫秒、丢包 0.5%、10 Mbit/s 的线路（`tools/Relay`），加 `AGAIN=1` 并给最后一人 `-coopleave=8`，这个人 8 秒后退出再重新加入
- 主机执行前的检查在 `Source/RimCoop/Specials.cs`（操作本身的特例）和 `Specials.Late.cs`（晚到一步的操作）。其中按变量名读取游戏内部数据，反编译代码里的变量名有时与真实的不同，改动后要跑 `python tools/check-names.py`
- `sh tools/fuzz-rounds.sh 秒数 首个种子 轮数` 连续几轮，每轮优先去以前没按过的地方；`python tools/coverage.py` 看还有哪些命令没发出过
- `tools/Test-Game.ps1` 单独跑一局（`-Guests 3` 三名加入者，`-Mods 文件` 多开这些模组，每行一个 packageId，`-GuestMods 文件` 让加入者用另一份列表来试拒绝加入，环境变量 `RIMWORLD_GAME` 指定游戏文件夹，`-Windowed` 开窗口并截图，`-Again` 最后一人离开后重新加入）
- `tools/Scan` 不开游戏就把模组扫描跑一遍，列出每个模组里会发给主机的操作，用来核对 `Lists/mods.tsv`
- `sh tools/release.sh` 为创意工坊准备 `Mod` 文件夹：重新编译但不留调试文件，并检查有没有多余的文件或本机的路径；之后在游戏的 Mod 配置里上传。封面图是 `Mod/About/Preview.png`，旧封面由 `tools/preview.py` 画出
- `python tools/orders.py` 从审查结果和 `tools/orders-manual.tsv` 生成 `Source/RimCoop/Lists`

## 许可证
[MIT](LICENSE)：可以自由使用、修改和再发布，保留版权声明即可。用到的 LiteNetLib 和 Harmony 有各自的许可证（都是 MIT）。

本模组与 Ludeon Studios 无关，免费，不含游戏的代码或素材。MIT 只适用于这个仓库里的内容，不适用于 RimWorld 本身。
