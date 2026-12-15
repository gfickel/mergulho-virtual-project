"""Import telemetry points from a CSV into the `telemetria` collection.

Writes through the backend's own Firestore client (database.db):
  - prod (BACKEND_DEBUG unset): real Firestore via Application Default
    Credentials. That is the VM's attached service account, or locally
    `gcloud auth application-default login` / GOOGLE_APPLICATION_CREDENTIALS.
  - BACKEND_DEBUG=1: the local Firestore emulator.

Run from src/backend:
    python -m scripts.import_telemetry_from_csv [path/to/file.csv] [-n N] [--dry-run]

Idempotent: each row gets a deterministic document id (see telemetry_doc_id)
written with set(), so re-running the same CSV upserts instead of duplicating.
Documents left over from older runs of this script (random ids from .add())
are not touched; delete them by hand if a clean collection is needed.
"""

import argparse
import csv
import hashlib
import os
import sys
from pathlib import Path

from tqdm import tqdm

# Allow `python scripts/import_telemetry_from_csv.py` from backend/ as well as
# `python -m scripts.import_telemetry_from_csv`. The direct form only puts
# scripts/ on sys.path, so `database` would not be importable without this.
if __name__ == "__main__" and __package__ in (None, ""):
    sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


BASE_DIR = Path(__file__).resolve().parent.parent  # points to `backend/`
# Default to the output from the conversion script
CSV_PATH = BASE_DIR / "services" / "my_wildlife_noronha_sharks.csv"


class Telemetry:
    def __init__(
        self,
        oid,
        title,
        date,
        latitude,
        longitude,
        notes,
    ):
        self.oid = oid
        self.title = title
        self.date = date
        self.latitude = latitude
        self.longitude = longitude
        self.notes = notes

    def to_dict(self):
        return vars(self)


def row_to_telemetry(row: dict) -> Telemetry:
    """
    Convert a CSV DictReader row into a Telemetry instance.
    """
    return Telemetry(
        oid=row["oid"],
        title=row["title"],
        date=int(row["date"]) if row["date"] else None,
        latitude=float(row["latitude"]) if row["latitude"] else 0.0,
        longitude=float(row["longitude"]) if row["longitude"] else 0.0,
        notes=row["notes"],
    )


def telemetry_doc_id(t: Telemetry) -> str:
    """Stable document id for a telemetry point.

    A sha1 over the fields that identify the point: the same row in a later
    import maps to the same document, and a point that genuinely differs gets
    a different one. `notes` is left out on purpose so that fixing a note and
    re-importing updates the point instead of duplicating it.
    """
    key = "|".join(
        str(v) for v in (t.oid, t.date, repr(t.latitude), repr(t.longitude), t.title)
    )
    return hashlib.sha1(key.encode("utf-8")).hexdigest()


def import_telemetry(
    csv_path: Path = CSV_PATH, max_linhas: int | None = None, dry_run: bool = False
):
    """
    Read the CSV and upsert each line into the 'telemetria' collection.
    """
    if not csv_path.exists():
        print(f"Error: CSV file not found at {csv_path}")
        return

    collection_ref = None
    if not dry_run:
        # Imported late: BACKEND_DEBUG decides emulator vs. ADC, and --dry-run
        # needs no credentials at all.
        from database import db

        collection_ref = db.collection("telemetria")

    seen = set()
    with csv_path.open(mode="r", encoding="utf-8", newline="") as f:
        reader = csv.DictReader(f)
        count = 0
        for row in tqdm(reader, desc="Importing telemetry", unit=""):
            telemetry = row_to_telemetry(row)
            doc_id = telemetry_doc_id(telemetry)
            seen.add(doc_id)
            if collection_ref is not None:
                collection_ref.document(doc_id).set(telemetry.to_dict())
            count += 1
            if max_linhas is not None and count >= max_linhas:
                break

    verb = "Validated (dry run, nothing written)" if dry_run else "Upserted"
    dupes = count - len(seen)
    suffix = f" ({dupes} duplicate rows collapsed)" if dupes else ""
    print(f"\n{verb} {count} telemetry records from {csv_path}{suffix}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(
        description="Imports telemetry data from a CSV file to Firestore."
    )
    parser.add_argument(
        "csv_path",
        nargs="?",
        default=str(CSV_PATH),
        help="Path to the CSV file (default: services/my_wildlife_noronha_sharks.csv).",
    )
    parser.add_argument(
        "-n",
        "--num-lines",
        type=int,
        default=None,
        help="Maximum number of lines to import (default: all).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Parse and validate the CSV without writing to Firestore.",
    )
    args = parser.parse_args()

    import_telemetry(
        csv_path=Path(args.csv_path), max_linhas=args.num_lines, dry_run=args.dry_run
    )
