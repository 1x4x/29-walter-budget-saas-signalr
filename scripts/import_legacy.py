#!/usr/bin/env python3
"""Offline migration from original Walter Budget JSON into one SaaS workspace.

Stop the SaaS server first. Back up the entire App_Data directory.
Usage:
  python3 scripts/import_legacy.py Data/payment-ledger.json App_Data your@email.com --overwrite
"""
import argparse
import json
import re
import shutil
import uuid
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo


def convert_budgets(original):
    if not isinstance(original, list) or len(original) > 100:
        raise ValueError("Expected 0–100 budgets.")
    cards = []
    for old in original:
        items = old.get("items", old.get("Items", []))
        if not isinstance(items, list) or len(items) > 20:
            raise ValueError("Each budget may have at most 20 items.")
        converted = []
        for i in items:
            value = i.get("amount", i.get("Amount", 0))
            value = float(value)
            if not -1e12 <= value <= 1e12:
                raise ValueError("Amount exceeds permitted range.")
            converted.append({
                "id": uuid.uuid4().hex,
                "name": str(i.get("name", i.get("Name", "")))[:200],
                "amount": round(value, 2),
                "paid": bool(i.get("paid", i.get("Paid", False))) if value < 0 else False,
            })
        cards.append({
            "id": uuid.uuid4().hex,
            "name": str(old.get("name", old.get("Name", "Budget")))[:100],
            "items": converted,
        })
    return cards


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("legacy_json", type=Path)
    parser.add_argument("data_dir", type=Path)
    parser.add_argument("account_email")
    parser.add_argument("--overwrite", action="store_true", help="Back up and replace the selected workspace's existing JSON.")
    args = parser.parse_args()

    accounts_path = args.data_dir / "accounts.json"
    accounts = json.loads(accounts_path.read_text(encoding="utf-8"))
    user = next((u for u in accounts.get("users", []) if u.get("email", "").lower() == args.account_email.lower()), None)
    if user is None:
        parser.error("Registered SaaS account not found.")
    ws = next((w for w in accounts.get("workspaces", []) if w.get("ownerId") == user["id"]), None)
    if ws is None:
        parser.error("No workspace owned by that account.")
    wsid = ws["id"]
    if re.fullmatch(r"[a-f0-9]{32}", wsid) is None:
        parser.error("Workspace ID is not a valid GUID.")

    source = json.loads(args.legacy_json.read_text(encoding="utf-8"))
    month = datetime.now(ZoneInfo("Europe/Stockholm")).strftime("%Y-%m")
    if isinstance(source, list):
        source = {"month": month, "budgets": source, "history": {}}
    if not isinstance(source, dict):
        parser.error("Unsupported legacy JSON format.")
    old_month = source.get("month", source.get("Month", month))
    if not re.fullmatch(r"\d{4}-\d{2}", str(old_month)):
        parser.error("Invalid legacy month.")
    history = source.get("history", source.get("History", {}))
    if not isinstance(history, dict):
        parser.error("Invalid history.")
    book = {
        "month": old_month,
        "revision": 0,
        "budgets": convert_budgets(source.get("budgets", source.get("Budgets", []))),
        "history": {m: convert_budgets(budgets) for m, budgets in history.items()},
    }

    path = args.data_dir / "workspaces" / (wsid + ".json")
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        if not args.overwrite:
            parser.error("Workspace JSON already exists. Stop server, back it up and pass --overwrite to replace.")
        backup = path.with_suffix(path.suffix + "." + datetime.now().strftime("%Y%m%d%H%M%S") + ".bak")
        shutil.copy2(path, backup)
        print("Existing workspace backed up:", backup)
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(book, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(path)
    print("Imported legacy Walter Budget data into workspace:", ws["name"], wsid)


if __name__ == "__main__":
    main()
