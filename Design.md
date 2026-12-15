# SolidWorks 組立検証アドイン設計

開発の背景と Runout の目的は [Background.md](Background.md) に記す。
この初期設計には、実装前に決める判定条件と受入基準を記す。

## 利用の流れ

利用者は SolidWorks で検証用アセンブリを開く。対象構成と工程表を指定し、検査を実行する。
アドインは完成状態の干渉とすきまを検査し、指定した順に組立工程を評価する。
アドインは検査結果に、失敗した工程、動かした構成品、干渉相手、測定値を表示する。
利用者は検査結果から SolidWorks 上の該当構成品を特定できる。

単体の `.SLDPRT` は構成品の形状取得と厚み分析に使う。
組み付けの検査では、`.SLDASM` の構成品インスタンスと組立座標を使う。

## 構成とデータの流れ

| 担当 | 受け取るデータ | 渡すデータ |
| --- | --- | --- |
| SolidWorks アドイン | 開いている文書、対象構成、工程表 | 検査実行と結果の表示 |
| ネイティブ形状の取得 | 文書、参照先の構成、構成品の状態 | 構成品 ID、ボディ、組立座標での配置 |
| 幾何検査 | ボディ、試行姿勢、許容条件 | 重なり、すきま、該当位置、判定の根拠 |
| 工程の評価 | 工程順、取付済み部品、移動の指定 | 工程単位の合否、妨げた構成品、未確定の区間 |
| 比較用の実行環境 | 同じ構成から生成した STEP、共通工程表、Runout の設定 | Runout の結果とアドインの結果の差分 |

構成品 ID はファイル名と区別する。同じ部品が複数箇所にある場合は、構成品 ID でそれぞれの配置を識別する。
アドインは同じ対象構成から形状と配置を取得する。取得時には参照構成、抑制状態、アセンブリ側の加工を考慮する。
検査対象の実体形状を解決できないときは、アドインが判定不能として報告する。
アドインは試行姿勢を検査用の形状に保持する。検査結果は元の構成品 ID に対応付ける。[SolidWorks の構成品取得](https://help.solidworks.com/2026/English/api/sldworksapi/Get_Bodies_in_Components_Example_CSharp.htm)

## 工程と結果の共通形式

Runout と SolidWorks の検査では、対象構成、部品 ID、組立座標系、長さの単位を一致させる。
比較では長さを mm、体積を mm³、角度を度で表す。

- 工程表には、工程 ID、固定する構成品、動かす構成品、順序、挿入方向、移動量、要求する最小すきま、許容接触の対象を記録する。
- 検査結果には、検査種別、工程 ID、構成品ペア、判定（合格・不合格・判定不能）、測定した距離や体積、経路の途中位置または区間を記録する。
- 許容条件には、接触、実体の重なり、要求すきまの不足をどう扱うかを記録する。意図した接触や圧入を扱う工程では、許容する相手と範囲を指定する。

最小すきまを取得できない場合は値に「未取得」を記録する。
アドインは判定不能な対象を合格に含めない。利用者は検査結果から判定不能の原因を特定できる。
経路上の違反位置を返すときは、初接触を確認した位置、衝突を観測した姿勢、未確定の区間を区別して記録する。

## 検査方法

| 検査 | 方針 |
| --- | --- |
| 完成状態の干渉 | 干渉認識で構成品ペアと重なり体積を取得する。[干渉結果 API](https://help.solidworks.com/2026/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IInterference_members.html) |
| 最小すきま | クリアランス検証と最短距離の公開 API を使う。[クリアランス検証 API](https://help.solidworks.com/2026/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IClearanceVerificationMgr_members.html) · [最短距離 API](https://help.solidworks.com/2025/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDoc2~ClosestDistance.html) |
| 指定姿勢の衝突 | 部品群を移動・回転させた試行姿勢ごとに干渉を検査する。[衝突検知 API](https://help.solidworks.com/2025/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ICollisionDetectionManager.html?id=5e91a0fd46804e8f83f6ddb109e7ce9e) |
| 指定した直線経路 | 固定側と移動側を決め、途中を含む全区間を検査する。連続判定には、適用できる範囲で SolidWorks の形状と距離を使う。 |
| 組立順 | 各工程で取付済みの構成品と固定側を対象に検査し、次の工程に渡す。取り外し方向で判定する場合は、対応する挿入経路を工程表に記録する。 |
| 肉厚 | SOLIDWORKS Utilities の厚み分析を使う。Runout と数値を比較するときは測定対象と測定条件を確認する。[厚み分析 API](https://help.solidworks.com/2026/english/api/swutilitiesapi/SolidWorks.Interop.gtswutilities~SolidWorks.Interop.gtswutilities.IThicknessAnalysis_members.html) |

直線移動で部品間の距離が減る量は、部品が移動した距離以下である。
離れた剛体間のすきまから要求値と誤差の余裕を引き、要求すきまを下回らずに進める区間を決める。
この方法で経路の全区間を判定できる条件を試験形状で確認する。許容接触を保ったまま滑る場合や微小すきまがある場合は、別の判定が必要かを調べる。
連続判定でメッシュが必要な場合は、ネイティブのボディからメモリ内で生成できる。[SolidWorks のメッシュ生成 API](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ITessellation_members.html)

## 比較用データ

1. 寸法が既知の試験用アセンブリを用意し、検証対象の構成を確定する。除外した構成品と理由を記録する。
2. 同じ構成から構成品単位の STEP を用意する。構成品インスタンスを識別できるようにし、組立座標での位置を保つ。部品数、配置、単位を照合する。
3. 共通の工程表に、部品が通る工程、完成状態で干渉するケース、経路の途中だけで干渉するケースを含める。取付順を変えると合否が変わる例も含める。
4. Runout の版、三角形化の条件、許容条件、検査結果を固定する。SolidWorks でネイティブの構成を開き、アドインで同じ工程表を使う。

検証用のモデルと検査結果はローカル作業領域で管理する。

## 合格条件

- 対象構成品、幾何検査の合否、干渉した構成品ペア、失敗工程が確認済みの基準結果と一致する。
- すきまと重なり体積の差は、試験開始前に決めた許容差に収まる。許容差は STEP の三角形化誤差とネイティブの測定条件を考慮して決める。
- Runout と SolidWorks が異なる結果を返す場合は、寸法から期待値を求められる形状、または SolidWorks のネイティブ実体で判定の根拠を確認する。
- 開始姿勢と終了姿勢が判定条件を満たしても、途中で干渉するケースは連続経路の検査で不合格と判定する。初接触位置の受入試験では、既知の位置と検査結果を照合する。
- SolidWorks からアドインを実行し、検査結果から対象構成品を特定できる。完了には、すべての必須工程を終点まで判定する必要がある。

## 開発の順序

| 段階 | 完了条件 |
| --- | --- |
| 共通形式を決める | ネイティブ文書から取るデータ、工程表、結果形式が揃う |
| 比較を一工程で試す | 部品が経路を通るケースと衝突するケースを Runout で区別できる |
| アドインの機能を増やす | 静的干渉、すきま、直線経路、組立順の順に試験形状で確認できる |
| 差分を解消する | 固定した試験ケースで結果の差が一件ずつ減り、合格済みの検査も引き続き合格する |
| 受入前に確認する | 同一部品の複数配置、意図した接触、途中だけの衝突、順序違いで誤判定を調べる |

## 開発環境

Windows x64 で動作する C# の COM アドインとして構成し、.NET Framework 4.8 を対象とする。
SolidWorks の公開 Interop アセンブリは `SLDWORKS.exe` と同じフォルダーにある DLL を参照する。
ビルドには Visual Studio Build Tools の MSBuild を使う。
.NET Framework 4.8 のターゲティングパックがない環境では、Microsoft の `Microsoft.NETFramework.ReferenceAssemblies` を開発時の参照に使う。[SolidWorks の C# アドイン](https://help.solidworks.com/2026/English/api/sldworksapiprogguide/Overview/Using_SolidWorks_C__Add-In_Wizard_to_Create_C__Add-In.htm) · [Microsoft の参照アセンブリ](https://learn.microsoft.com/en-us/dotnet/standard/assembly/reference-assemblies)

比較には uv で管理する Python と、Runout の STEP および重なり体積の追加機能を使う。
比較を始める前に、Runout の版、精度設定、実行環境を記録する。
