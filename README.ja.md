# CodeD.CSV2Heatmap

**CSVのグリッドデータとXYZ点群から、ヒートマップ画像を描画する.NETライブラリです。** AFMの表面形状、プロフィロメータの高さマップ、強度分布を、SIMDで高速に画像化します。

日本語 | [English](README.md)

**[ブラウザで試す](https://dck-jp.github.io/CodeD.CSV2Heatmap/)。** CSV または XYZ をページにドロップすると、このライブラリが手元のブラウザでヒートマップを描画します。インストールも、ファイルのアップロードも不要です。

速度比較（matplotlib / ScottPlot / OxyPlot、4000×4000 を含む）と Quick start は [English README](README.md#benchmarks) に実測値があります。下の画像はこのライブラリで描いたものです。

<table>
  <tr>
    <td align="center" valign="top">
      <img src="docs/images/afm-surface.png" width="420" alt="AFM風の表面形状。単分子段差、島、ピット、スクラッチ">
    </td>
    <td align="center" valign="top">
      <img src="docs/images/profilometer-height.png" width="420" alt="プロフィロメータ風の高さマップ。研削目と摩耗溝">
    </td>
  </tr>
  <tr>
    <td align="center" valign="top">
      <img src="docs/images/xyz-point-cloud.png" width="420" alt="XYZ点群。基板上の球冠と小さな粒子">
    </td>
    <td align="center" valign="top">
      <img src="docs/images/intensity-log.png" width="420" alt="対数スケールの強度マップ。集光スポットと回折リング">
    </td>
  </tr>
</table>

2Dマップデータ（CSV形式）からヒートマップ画像を生成します。表面粗さ測定、X線集光強度分布、点群データなど、科学計測データの可視化に向いています。

**対応データ形式:**
- **Grid Data** (Height Map / Surface Map / Intensity Map / Raster Map)
- **Point Cloud Data** (XYZ Format / Scatter Data / Tabular XYZ Data)

グリッド形式およびXYZ形式のデータをサポートし、高速な並列処理とSIMD最適化により効率的に画像を生成します。

[![.NET Standard 2.0](https://img.shields.io/badge/.NET%20Standard-2.0-blue.svg)](https://docs.microsoft.com/en-us/dotnet/standard/net-standard)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

## 特徴

- 📊 **複数のデータ形式をサポート**: Grid Data形式とPoint Cloud Data（XYZ形式）の両方に対応
- 🎨 **多彩なカラーモード**: レインボー、モノクロ、ブラック-パープル-ホワイト
- 🚀 **高速処理**: 並列処理とSIMD最適化による高速なビットマップ生成
- 🔧 **画像処理機能**: 平面補正、回転、トリミングなどの基本的な画像処理
- 📈 **データ変換**: 線形、対数、自然対数スケールでのデータ変換
- 🔌 **SkiaSharp基盤**: クロスプラットフォーム対応のグラフィックスライブラリを使用

## 想定される用途

- 表面粗さ測定データ (Surface Map / Height Map)
- X線集光強度分布 (Intensity Map / Raster Map)
- 温度分布・濃度分布の可視化
- 点群データ (Point Cloud Data) の2D投影
- 散布データ (Scattered Data) のグリッド化と可視化
- その他の2Dマップデータ (Grid Data / Raster Data)

## インストール

### NuGetパッケージ

```bash
dotnet add package CodeD.CSV2Heatmap
```

### 手動ビルド

```bash
git clone https://github.com/dck-jp/CodeD.CSV2Heatmap.git
cd CodeD.CSV2Heatmap
dotnet build src/CodeD.CSV2Heatmap/CodeD.CSV2Heatmap.csproj -c Release
```

## 必要要件

- .NET Standard 2.0 以上

## 依存関係

このライブラリは以下のNuGetパッケージを使用しています：

- **SkiaSharp** 2.88.8 以上 - 画像生成・画像処理のためのクロスプラットフォーム2Dグラフィックスライブラリ
- **UTF.Unknown** 2.5.1 - CSVファイルのパースに使用する文字エンコーディング検出ライブラリ

## 使い方

詳細な使用例とコードサンプルについては、[docs/USAGE.md](docs/USAGE.md)を参照してください。

## サポートされるファイル形式

### Grid Data形式（GridCSV / 2D Map Data）

グリッド状に配置された数値データを表すフォーマットです。表面粗さ測定（Height Map / Surface Map）、X線集光強度（Intensity Map）、ラスターデータ（Raster Map / Raster Data）などで広く使われています。

```
# ヘッダー行（オプション）
1.0	2.0	3.0	4.0
2.5	3.5	4.5	5.5
3.0	4.0	5.0	6.0
```

- **区切り文字**: タブ、カンマ、スペース
- **ヘッダー**: 文字列を含む行は自動的にヘッダーとして認識
- **データ**: 数値のみの行

### Point Cloud Data形式（XYZ Format）

X座標、Y座標、Z値を持つ点群データです。散布データ（Scatter Data / Scattered Data）、テーブル形式のXYZデータ（Tabular XYZ Data）、多値グリッド点（Multi-Value Grid Points）として、様々な科学計測で使用されます。

```
X	Y	Z1	Z2	Z3
0	0	10.5	20.0	30.5
1	0	11.0	21.5	31.0
0	1	12.0	22.0	32.0
```

- **区切り文字**: タブ、カンマ、スペース
- **カラム**: X座標、Y座標、Z値（複数列可能）
- **変換**: 自動的にグリッド形式に変換されます

**注意**: XYZ形式のデータは、等間隔のグリッド上に配置されたポイントを想定しています。不規則な配置の点群データの場合、適切に補間されない可能性があります。

## パフォーマンス

このライブラリは以下の最適化技術を使用しています：

- **並列処理**: マルチコアCPUを活用した並列計算
- **SIMD最適化**: Vector<T>を使用した高速演算
- **非同期処理**: ファイルI/Oの非同期化
- **メモリ効率**: 直接ピクセルアクセスによる高速化

## サンプル

`samples/`ディレクトリに以下のサンプルファイルがあります：

- `grid_sample_simple.txt` - シンプルな5x5グリッドデータ（Grid Data形式）
- `grid_sample_temperature.csv` - 温度分布の8x6グリッド（2D Map Data形式）
- `xyz_sample.txt` - XYZ座標の点群データ（Point Cloud Data形式）
- `xyz_sample2.txt` - 追加のXYZサンプル（Scatter Data形式）

詳細な使用例は`samples/README.md`を参照してください。

## テスト

```bash
cd tests/CodeD.CSV2Heatmap.Tests
dotnet test
```

テストには以下が含まれます：

- GridCsvParserの単体テスト
- XyzCsvParserの単体テスト
- HeatmapRendererの単体テスト
- 各種ファイル形式のパーステスト

## ライセンス

このプロジェクトはMITライセンスの下で公開されています。詳細は[LICENSE](LICENSE)ファイルを参照してください。

## 貢献

プルリクエストを歓迎します！大きな変更の場合は、まずissueを開いて変更内容を議論してください。

1. このリポジトリをフォーク
2. フィーチャーブランチを作成 (`git checkout -b feature/amazing-feature`)
3. 変更をコミット (`git commit -m 'Add some amazing feature'`)
4. ブランチにプッシュ (`git push origin feature/amazing-feature`)
5. プルリクエストを作成

## 作者

**dck-jp**


## 変更履歴

[CHANGELOG.md](CHANGELOG.md) を確認お願いします

---

⭐ このプロジェクトが役に立った場合は、スターをつけていただけると嬉しいです！
