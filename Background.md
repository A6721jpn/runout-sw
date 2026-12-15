# Runout を参考にした SolidWorks の組立検証

## 発端

アセンブリの設計時に、完成状態の干渉とすきま、組み付け途中の衝突を確認する。
完成状態ですきまがある部品同士でも、取付順や挿入方向によって組み付け途中に衝突することがある。

SolidWorks で開いているネイティブの部品とアセンブリに対して、この検証を繰り返し実行できるアドインを開発する。
設計と開発順は [Design.md](Design.md) に記す。

## Runout の原理と開発元の狙い

Runout は Axial Compute が公開した幾何検証ライブラリである。
部品形状と配置を受け取り、干渉、すきま、肉厚を計算する。
組立順、移動方向、移動量を指定すると、Runout は取付済み部品に対する直線の引き抜き経路を連続検査する。
剛体の移動として成立する引き抜き経路は、逆にたどれば挿入経路になる。
回転を含む検査では、与えた姿勢ごとの結果を返す。[Runout の機能と制約](https://github.com/Axial-Compute/runout)

剛体が占める範囲は、部品の形状と姿勢で決まる。
組み付けの幾何検査では、接触や重なりが許容範囲内に収まり、部品が完成位置まで移動できるかを判定する。
工程ごとに判定し、取付順を変えたときにどの工程の結果が変わるかを調べる。

開発元は、人や AI が試作前に設計案を繰り返し改善できるよう、物理的な失敗を工程や要因ごとに検査する構想を示している。
高速な幾何検査で候補を絞り、詳しい検証が必要な案には物理シミュレーションや実機試験を行う。
創業者は Runout をこの構想の最初の実装と位置付けている。[創業者の記事](https://x.com/i/article/2128148353930215424)

## SolidWorks で実装する範囲

SolidWorks Design の公開 API から、開いている `.SLDPRT` のボディと、`.SLDASM` の構成、構成品、配置を取得できる。
干渉認識、クリアランス検証、指定姿勢での衝突検知、厚み分析には標準機能を利用できる。
アドインは組立順を評価し、指定した直線経路を全区間で判定する。[構成品のボディ取得](https://help.solidworks.com/2026/English/api/sldworksapi/Get_Bodies_in_Components_Example_CSharp.htm) · [干渉認識 API](https://help.solidworks.com/2026/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IInterferenceDetectionMgr.html) · [衝突検知 API](https://help.solidworks.com/2025/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ICollisionDetectionManager.html?id=5e91a0fd46804e8f83f6ddb109e7ce9e)

Runout との比較には、同じネイティブアセンブリから作った STEP を使う。
アドインの通常入力はネイティブ文書と工程表である。
MuJoCo と連携する場合、SolidWorks が形状を渡し、MuJoCo が接触をシミュレーションする。[Runout の MuJoCo 連携](https://github.com/Axial-Compute/runout#mujoco-warp-contact)

## 検証の進め方

寸法が既知の試験形状で検証用アセンブリを作る。
たとえば変形を前提にする部品を工程から除く場合は、構成品と理由を記録する。
指定した取付順で部品が通る工程と、取付順や挿入経路を変えると部品が衝突する工程を残す。

検証用構成から構成品単位の STEP を生成し、Runout と SolidWorks の双方に同じ工程を与える。
両者の合否、干渉した構成品ペア、失敗工程を照合する。距離と体積は事前に定めた許容差で比較する。
結果が異なる場合は、モデル、工程、判定条件のどこに原因があるかを一件ずつ調べる。
初接触位置の評価には、寸法から初接触位置を求められる試験形状を使う。
