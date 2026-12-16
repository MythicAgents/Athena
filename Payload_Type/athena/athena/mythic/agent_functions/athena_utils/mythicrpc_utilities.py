import base64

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
