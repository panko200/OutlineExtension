# プラグイン情報

[![Release](https://img.shields.io/github/v/release/panko200/SAM3CutoutPlugin)](https://github.com/panko200/SAM3CutoutPlugin)
[![Downloads](https://img.shields.io/github/downloads/panko200/SAM3CutoutPlugin/total)](https://github.com/panko200/SAM3CutoutPlugin/releases/latest)
[![License](https://img.shields.io/github/license/panko200/SAM3CutoutPlugin)](https://github.com/panko200/SAM3CutoutPlugin/blob/master/LICENSE)
[![Last Commit](https://img.shields.io/github/last-commit/panko200/SAM3CutoutPlugin)](https://github.com/panko200/SAM3CutoutPlugin/commits/master)

縁取り（拡張）  
製作者：Panko200  
配布場所：https://github.com/panko200/OutlineExtension

## 概要

YukkuriMovieMaker4 にて動作するプラグインです。  
縁取りの種類として、実線・点線・破線・鎖線・二重線・波線を選択できるようにした縁取りです。

## 使用方法

1. プラグインをインストールして YMM4 を起動する。
2. アイテムを追加し、映像エフェクトから、「縁取り（拡張）」を適用する。
3. 任意の設定にすれば、動きます。

## アンインストール方法

1. YMM4を起動して`ヘルプ(H)`>`その他`>`プラグインフォルダを開く`をクリックする。
2. YMM4を終了する。
3. `OutlineExtension`という名前のフォルダを削除する。

## 注意点

OS : Windows11 (64bit)  
ゆっくりMovieMaker4 : v4.53.0.1  
CPU : Ryzen 7 9700X  
GPU : NVIDIA Geforce RTX 4070 Ti  
RAM : DDR5 32GB x2 (64GB)  
にて動作確認をしています。

### 運用上の注意

BitmapToVectorというものを使って、ラスター画像を内部でベクターに変換しているため、少し形がゆがむかもしれません。

_免責事項: 作者は、本プラグインの使用または使用不能に起因するいかなる損害についても、一切の責任を負いません。_

## アップデート内容

v0.1.0  
公開

## ライセンス

このプラグインは、以下のオープンソースライブラリを使用しています。

BitmapToVector

- License: GNU GPL v3.0

SkiaSharp

- License: MIT License

また、このプラグイン自体のライセンスは、  
GPL-3.0-or-later  
となります。

[GPL-3.0-or-later](./LICENSE)
