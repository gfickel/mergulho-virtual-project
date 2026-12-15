"""query_avistamentos' has_more, and the import scripts' Firestore wiring."""

from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest

from services import avistamentos as svc


def _fake_db(n_docs_returned: int):
    """A db whose query chain streams n_docs_returned docs and records limit()."""
    docs = []
    for i in range(n_docs_returned):
        d = MagicMock()
        d.to_dict.return_value = {"registro": f"r{i}"}
        docs.append(d)
    query = MagicMock()
    query.order_by.return_value = query
    query.where.return_value = query
    query.offset.return_value = query
    query.limit.return_value = query
    query.stream.return_value = iter(docs)
    db = MagicMock()
    db.collection.return_value = query
    return db, query


@pytest.mark.parametrize(
    "returned, expect_items, expect_more",
    [(10, 10, False), (11, 10, True), (3, 3, False)],
    ids=["full-last-page", "more-behind", "partial-page"],
)
def test_has_more_uses_one_row_lookahead(returned, expect_items, expect_more):
    db, query = _fake_db(returned)
    with patch.object(svc, "db", db):
        items, page, page_size, has_more = svc.query_avistamentos(page=2, page_size=10)
    query.offset.assert_called_once_with(10)
    query.limit.assert_called_once_with(11)
    assert len(items) == expect_items
    assert has_more is expect_more


def test_import_scripts_import_without_credentials():
    # Importing must not touch serviceAccountKey.json or firebase_admin; the
    # Firestore client is only pulled in when a real (non-dry) import runs.
    import scripts.import_sightings_from_csv as s1
    import scripts.import_telemetry_from_csv as s2

    for mod in (s1, s2):
        src = Path(mod.__file__).read_text(encoding="utf-8")
        assert "serviceAccountKey" not in src
        assert "firebase_admin" not in src


def _telemetry_csv(tmp_path, rows):
    p = tmp_path / "t.csv"
    lines = ["oid,title,date,latitude,longitude,notes"] + rows
    p.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return p


def test_telemetry_ids_are_deterministic_and_upsert(tmp_path):
    from scripts import import_telemetry_from_csv as imp

    csv_path = _telemetry_csv(
        tmp_path,
        [
            "shark-1,Tag A,1700000000,-3.85,-32.42,first",
            "shark-1,Tag A,1700000600,-3.86,-32.43,second",
            "shark-1,Tag A,1700000000,-3.85,-32.42,first (note edited)",  # same point
        ],
    )
    db = MagicMock()
    with patch("database.db", db):
        imp.import_telemetry(csv_path)
        imp.import_telemetry(csv_path)  # re-run

    coll = db.collection.return_value
    ids = [c.args[0] for c in coll.document.call_args_list]
    assert len(ids) == 6
    assert len(set(ids)) == 2  # two distinct points, no matter how often imported
    coll.add.assert_not_called()
    coll.document.return_value.set.assert_called()


def test_telemetry_dry_run_writes_nothing(tmp_path):
    from scripts import import_telemetry_from_csv as imp

    csv_path = _telemetry_csv(tmp_path, ["shark-1,Tag A,1700000000,-3.85,-32.42,x"])
    db = MagicMock()
    with patch("database.db", db):
        imp.import_telemetry(csv_path, dry_run=True)
    db.collection.assert_not_called()


def test_sightings_import_upserts_by_registro_and_skips_bad_ids(tmp_path):
    from scripts import import_sightings_from_csv as imp

    header = (
        "registro,nome_popular,nome_cientifico,observador,classificacao_observador,"
        "dia_registro,mes_registro,ano_registro,local,quantidade,comportamento,"
        "tamanho_estimado,sexo,interacao,modo_registro,link_instagram,dia_anotacao,"
        "mes_anotacao,ano_anotacao,responsavel_anotacao,operadora_empresa_foto,"
        "Recebido_por,observação,outra_ID,Concatenado"
    )
    blank_tail = "," * 24
    p = tmp_path / "s.csv"
    p.write_text(
        "\n".join([header, "101" + blank_tail, "a/b" + blank_tail, "102" + blank_tail]) + "\n",
        encoding="utf-8",
    )
    db = MagicMock()
    with patch("database.db", db):
        imp.import_avistamentos(p)
    coll = db.collection.return_value
    assert [c.args[0] for c in coll.document.call_args_list] == ["101", "102"]
