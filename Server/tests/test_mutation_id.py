from unittest.mock import patch
from uuid import UUID

from models.mutation_id import new_mutation_token


def test_mutation_tokens_keep_uuidv7_timestamp_and_distinguish_same_millisecond():
    with patch("models.mutation_id.time_ns", return_value=1_700_000_123_456_000_000):
        first, second = new_mutation_token(), new_mutation_token()
    assert len(first) == 32
    assert UUID(hex=first).version == 7
    assert int(first[:12], 16) == 1_700_000_123_456
    assert first != second
