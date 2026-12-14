"""Pagination tests for services.telemetria (Firestore mocked at the module)."""

from unittest.mock import MagicMock, patch

from services.telemetria import query_telemetria


def _run(n_docs_returned: int, page: int, page_size: int):
    """Run query_telemetria against a mock whose stream() yields n docs.

    Returns (result, limit_mock) so tests can assert on the requested limit.
    """
    docs = []
    for i in range(n_docs_returned):
        doc = MagicMock()
        doc.to_dict.return_value = {"oid": "dev", "date": i}
        docs.append(doc)

    with patch("services.telemetria.db") as mock_db:
        base = mock_db.collection.return_value.order_by.return_value
        base.offset.return_value.limit.return_value.stream.return_value = docs
        result = query_telemetria(page=page, page_size=page_size)
        base.offset.assert_called_once_with((page - 1) * page_size)
        return result, base.offset.return_value.limit


def test_full_last_page_has_no_next():
    # Exactly 20 records, page size 10: page 2 comes back full (10 rows) but
    # nothing lies beyond it, so "Próxima" must not be offered.
    (items, page, page_size, has_more), limit = _run(10, page=2, page_size=10)

    limit.assert_called_once_with(11)  # one sentinel row past the page
    assert len(items) == 10
    assert (page, page_size) == (2, 10)
    assert has_more is False


def test_sentinel_row_signals_next_page_and_is_trimmed():
    (items, _page, _page_size, has_more), limit = _run(11, page=1, page_size=10)

    limit.assert_called_once_with(11)
    assert has_more is True
    assert len(items) == 10                    # the sentinel is not shown
    assert [i["date"] for i in items] == list(range(10))


def test_short_page_has_no_next():
    (items, _page, _page_size, has_more), _limit = _run(3, page=1, page_size=10)
    assert len(items) == 3
    assert has_more is False
