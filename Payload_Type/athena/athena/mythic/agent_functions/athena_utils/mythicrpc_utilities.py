import base64
import json

import mythic_container.MythicRPC as mythic_rpc
from mythic_container.MythicCommandBase import (
    PTTaskMessageAllData,
    PTTaskProcessResponseMessageResponse,
)
from mythic_container.MythicRPC import (
    MythicRPCFileCreateMessage,
    MythicRPCFileCreateMessageResponse,
    MythicRPCFileGetContentMessage,
    MythicRPCFileSearchMessage,
    SendMythicRPCFileCreate,
    SendMythicRPCFileGetContent,
    SendMythicRPCFileSearch,
)


async def get_mythic_file_bytes(file_id: str) -> bytes:
    file_resp = await SendMythicRPCFileGetContent(
        MythicRPCFileGetContentMessage(AgentFileId=file_id)
    )
    if not file_resp.Success:
        raise Exception(f"Failed to get file contents: {file_resp.Error}")
    return file_resp.Content


async def get_mythic_file(file_id: str) -> str:
    content = await get_mythic_file_bytes(file_id)
    return base64.b64encode(content).decode("utf-8")


async def get_mythic_file_name(file_id: str) -> str:
    file_data = await SendMythicRPCFileSearch(
        MythicRPCFileSearchMessage(AgentFileID=file_id)
    )
    if not file_data.Success:
        raise Exception(f"Failed to search for file: {file_data.Error}")
    if not file_data.Files:
        raise Exception(f"File with ID: {file_id} not found.")
    return file_data.Files[0].Filename


async def create_mythic_file(
    task_id: int,
    file_contents: bytes,
    file_name: str,
    delete_after_fetch: bool = True,
) -> MythicRPCFileCreateMessageResponse:
    file_create = MythicRPCFileCreateMessage(
        task_id,
        DeleteAfterFetch=delete_after_fetch,
        FileContents=file_contents,
        Filename=file_name,
    )
    file_create_resp = await SendMythicRPCFileCreate(file_create)
    if not file_create_resp.Success:
        raise Exception(f"Failed to create file: {file_create_resp.Error}")
    return file_create_resp


async def create_mythic_artifact(
    task_id: int,
    artifact_message: str,
    base_artifact_type: str,
    artifact_host: str | None = None,
) -> None:
    if not artifact_message:
        return
    await mythic_rpc.SendMythicRPCArtifactCreate(
        mythic_rpc.MythicRPCArtifactCreateMessage(
            TaskID=task_id,
            ArtifactMessage=artifact_message,
            BaseArtifactType=base_artifact_type,
            ArtifactHost=artifact_host,
        )
    )


_ARTIFACT_ACTION_MAP: dict[str, str] = {
    "pc": "Process Create",
    "pi": "Process Inject",
    "fw": "File Write",
    "fc": "File Create",
    "fd": "File Delete",
    "fo": "File Open",
    "fm": "File Modify",
    "rr": "Registry Read",
    "rw": "Registry Write",
    "rd": "Registry Delete",
    "nc": "Network Connection",
    "nl": "Network Listen",
    "ac": "API Called",
}


async def process_artifact_response(
    task: PTTaskMessageAllData,
    response: object,
) -> PTTaskProcessResponseMessageResponse:
    resp = PTTaskProcessResponseMessageResponse(TaskID=task.Task.ID, Success=True)
    if not isinstance(response, dict):
        return resp

    raw_events = response.get("ev")
    if not raw_events:
        return resp

    lines = raw_events if isinstance(raw_events, list) else str(raw_events).splitlines()
    for entry in lines:
        if isinstance(entry, dict):
            record = entry
        elif isinstance(entry, str) and entry.strip():
            try:
                record = json.loads(entry)
            except json.JSONDecodeError:
                continue
            if not isinstance(record, dict):
                continue
        else:
            continue

        code = str(record.get("a") or "").strip().lower()
        base_type = _ARTIFACT_ACTION_MAP.get(code)
        message = str(record.get("m") or "").strip()
        host = str(record.get("h") or "").strip() or None
        if base_type and message:
            await create_mythic_artifact(
                task.Task.ID,
                message,
                base_type,
                artifact_host=host,
            )

    return resp
