#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
与 Dr-hydra/Delta-Force-Harmonica 的黄金样本做逐音交叉验证。

为什么要这个脚本：
    本工具「和弦归并 → 移调/音域 → 指法动态规划」这一层，与上述项目（网页端 + WPF 桌面端）
    是各自独立实现的同一套乐理模型。它的测试目录里带着 5 份由网页端生成的黄金样本
    （scale / chords / modifiers / random / tempo-map），每份都记录了输入音符与期望的
    按键、八度修饰、半音修饰、指法代价、修饰键切换次数、最佳移调。
    把同一批输入喂给本工具，逐音比对，就能在不进游戏的情况下验证乐理链路。

用法：
    python tools/verify-fixtures.py                 # 需要先编译（Debug 版即可，不需要管理员）
    python tools/verify-fixtures.py --exe <path>    # 指定 exe
    python tools/verify-fixtures.py --offline <dir> # 用本地已下载的样本目录

依赖：只用到 Python 标准库；样本首次运行会从 GitHub 下载并缓存到临时目录。
"""

import argparse
import csv
import json
import os
import subprocess
import sys
import tempfile
import urllib.request

FIXTURES = ["scale", "chords", "modifiers", "random", "tempo-map"]
RAW_URL = ("https://raw.githubusercontent.com/Dr-hydra/Delta-Force-Harmonica/main/"
           "desktop/DFH.Core.Tests/Fixtures/{}.json")


def find_exe(explicit):
    if explicit:
        return explicit
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    candidates = (
        os.path.join("src", "DFHarmonicaBot.App", "bin", "Release", "net8.0", "DFHarmonicaBot.exe"),
        os.path.join("src", "DFHarmonicaBot.App", "bin", "Release", "net8.0", "DFHarmonicaBot"),
        os.path.join("src", "DFHarmonicaBot.App", "bin", "Debug", "net8.0", "DFHarmonicaBot.exe"),
        os.path.join("src", "DFHarmonicaBot.App", "bin", "Debug", "net8.0", "DFHarmonicaBot"),
        os.path.join("publish", "win-x64", "DFHarmonicaBot.exe"),
    )
    for rel in candidates:
        path = os.path.join(root, rel)
        if os.path.exists(path):
            return path
    sys.exit("找不到 DFHarmonicaBot 可执行文件，请先运行 dotnet build DFHarmonicaBot.sln -c Release。")


def load_fixture(name, cache_dir, offline_dir):
    local = os.path.join(offline_dir or cache_dir, name + ".json")
    if os.path.exists(local):
        with open(local, encoding="utf-8") as handle:
            return json.load(handle)

    if offline_dir:
        sys.exit("离线目录里缺少 " + name + ".json")

    os.makedirs(cache_dir, exist_ok=True)
    url = RAW_URL.format(name)
    print("下载样本 " + url)
    with urllib.request.urlopen(url, timeout=30) as response:
        data = response.read()
    with open(local, "wb") as handle:
        handle.write(data)
    return json.loads(data.decode("utf-8"))


def run_mapping(exe, notes, transpose, work_dir):
    in_path = os.path.join(work_dir, "fixture_in.csv")
    out_path = os.path.join(work_dir, "fixture_out.csv")
    report_path = os.path.join(tempfile.gettempdir(), "dfhb-mapnotes.txt")

    with open(in_path, "w", encoding="utf-8") as handle:
        handle.write("pitch,start,duration\n")
        for note in notes:
            handle.write("{0},{1},{2}\n".format(note["pitch"], note["start"], note["duration"]))

    # stdin 也要断开：程序是 WinExe，继承来的标准句柄可能让它挂住
    subprocess.run([exe, "--mapnotes", in_path, "--transpose", str(transpose),
                    "--csv", out_path, "--best", "--best-reference"],
                   stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                   timeout=300, check=False)

    with open(out_path, encoding="utf-8-sig", newline="") as handle:
        rows = list(csv.DictReader(handle))

    reference = None
    if os.path.exists(report_path):
        with open(report_path, encoding="utf-8-sig") as handle:
            for line in handle:
                if line.startswith("bestTransposeReference="):
                    reference = int(line.strip().split("=")[1])
    return rows, reference


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default=None, help="DFHarmonicaBot.exe 路径")
    parser.add_argument("--offline", default=None, help="本地样本目录（离线）")
    args = parser.parse_args()

    exe = find_exe(args.exe)
    cache_dir = os.path.join(tempfile.gettempdir(), "dfhb-fixtures")
    work_dir = tempfile.mkdtemp(prefix="dfhb-verify-")

    print("被测程序: " + exe)
    print("")
    print("%-11s %6s %6s %5s %5s %5s %6s %6s" %
          ("样本", "输入音", "可演奏", "音高", "指法", "代价", "切换", "bestT"))
    print("-" * 62)

    all_ok = True
    for name in FIXTURES:
        fixture = load_fixture(name, cache_dir, args.offline)
        expected = fixture["conversion"]["notes"]
        rows, reference = run_mapping(exe, fixture["mono"]["notes"], fixture["decoded"]["transpose"], work_dir)

        pitch_ok = len(rows) == len(expected) and all(
            int(row["pitch_effective"]) == note["pitch"] for row, note in zip(rows, expected))
        fingering_ok = len(rows) == len(expected) and all(
            (row["key"], int(row["octave"]), row["sharp"] == "1") ==
            (note["key"], note["octaveModifier"], note["sharp"]) for row, note in zip(rows, expected))
        cost_ok = bool(rows) and abs(float(rows[0]["cost_total"]) - fixture["conversion"]["cost"]) < 1e-6
        changes_ok = bool(rows) and int(rows[0]["modifier_changes"]) == fixture["conversion"]["modifierChanges"]
        transpose_ok = reference == fixture["bestTranspose"]

        ok = pitch_ok and fingering_ok and cost_ok and changes_ok and transpose_ok
        all_ok = all_ok and ok

        print("%-11s %6d %6d %5s %5s %5s %6s %6s" %
              (name, len(fixture["mono"]["notes"]), len(expected),
               "OK" if pitch_ok else "X", "OK" if fingering_ok else "X",
               "OK" if cost_ok else "X", "OK" if changes_ok else "X",
               ("%d/%d" % (reference, fixture["bestTranspose"])) if transpose_ok else
               ("%s/%s" % (reference, fixture["bestTranspose"]))))

    print("-" * 62)
    print("结论: " + ("全部黄金样本逐音一致（音高 / 按键 / 八度 / 半音 / 代价 / 切换次数 / 参考口径最佳移调）"
                    if all_ok else "存在差异，见上表"))
    return 0 if all_ok else 1


if __name__ == "__main__":
    sys.exit(main())
