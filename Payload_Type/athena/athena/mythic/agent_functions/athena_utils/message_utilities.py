from mythic_container.MythicRPC import (
    MythicRPCResponseCreateMessage,
    SendMythicRPCResponseCreate,
)


async def send_agent_message(message: str, task):
    resp = await SendMythicRPCResponseCreate(
        MythicRPCResponseCreateMessage(
            TaskID=task.ID,
            Response=message.encode("utf-8"),
        )
    )
    return resp
