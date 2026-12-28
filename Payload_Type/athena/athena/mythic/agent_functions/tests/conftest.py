from types import SimpleNamespace
from unittest.mock import AsyncMock

import mythic_container.MythicRPC as mythic_rpc
import pytest


@pytest.fixture(autouse=True)
def mock_send_mythic_artifact_create(monkeypatch):
    mock = AsyncMock(return_value=SimpleNamespace(Success=True, Error=""))
    monkeypatch.setattr(mythic_rpc, "SendMythicRPCArtifactCreate", mock)
    return mock
