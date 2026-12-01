#!/usr/bin/env python3
"""
D5: обновление pinned-хешей в trusted_assets.json.

Как пользоваться:
  python tools/update_trusted_assets.py --check   # только сверить (exit 1 при расхождении)
  python tools/update_trusted_assets.py           # обновить хеши и размеры

Что делает: скачивает каждый источник активов с kind="pinned" по их URL,
считает SHA-256 и сверяет с зашитым в trusted_assets.json. Расхождение —
это либо новый официальный релиз, либо скомпрометированный источник:
обновляйте хеши ТОЛЬКО после проверки URL на официальность и обязательно
сделайте git diff перед коммитом (скрипт не подтверждает, что источник честный).
Активы других kind (adoptium-api, remote-sha256, manifest-sha256) проверяются
в рантайме самим лаунчером — их здесь не трогаем.
"""
import argparse
import datetime
import hashlib
import json
import pathlib
import sys
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parent.parent
MANIFEST = ROOT / "trusted_assets.json"
TIMEOUT = 60
UA = "KVANTLauncher-trusted-assets-updater/1.0"


def fetch(url: str) -> bytes:
    req = urllib.request.Request(url, headers={"User-Agent": UA})
    with urllib.request.urlopen(req, timeout=TIMEOUT) as resp:
        return resp.read()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true",
                        help="не изменять файл, выйти с кодом 1 при расхождении")
    parser.add_argument("--path", default=str(MANIFEST),
                        help="путь к trusted_assets.json")
    args = parser.parse_args()

    # utf-8-sig: читаем и с BOM (Windows-редакторы могли сохранить файл с ним)
    with open(args.path, encoding="utf-8-sig") as f:
        data = json.load(f)

    diffs = []
    errors = []
    ok = 0
    updated = []

    for asset in data.get("assets", []):
        if asset.get("kind") != "pinned":
            continue
        for src in asset.get("sources", []):
            url = src.get("url", "")
            expected = (src.get("sha256") or "").lower()
            if not url:
                continue
            try:
                blob = fetch(url)
            except Exception as ex:  # noqa: BLE001 — отчёт, а не стек
                errors.append(f"[FAIL] {asset['id']}: {url} — {ex}")
                continue
            actual = hashlib.sha256(blob).hexdigest()
            if actual == expected:
                ok += 1
                print(f"[ OK ] {asset['id']}: sha256 совпал ({url})")
                continue
            diffs.append(f"[DIFF] {asset['id']}: {url}\n"
                         f"       ожидалось {expected}\n"
                         f"       получено  {actual} (размер {len(blob)})")
            if not args.check:
                src["sha256"] = actual
                src["size"] = len(blob)
                updated.append(asset["id"])

    for line in errors:
        print(line)
    for line in diffs:
        print(line)

    if updated:
        data["generated"] = datetime.date.today().isoformat()
        with open(args.path, "w", encoding="utf-8", newline="\n") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
            f.write("\n")
        print(f"\nОбновлены хеши активов: {', '.join(sorted(set(updated)))}")
        print("Сделайте git diff и проверьте URL перед коммитом.")

    if errors:
        print(f"\nИтого: ok={ok}, расхождений={len(diffs)}, ошибок сети={len(errors)}")
        return 2
    if args.check and diffs:
        print(f"\nИтого: ok={ok}, расхождений={len(diffs)} (режим --check, файл не тронут)")
        return 1
    print(f"\nИтого: ok={ok}, расхождений={len(diffs)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
