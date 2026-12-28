import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.mythicrpc_utilities import *

_STYPE_MASK = 0x0FFFFFFF
_STYPE_DISKTREE = 0


class GetSharesArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hosts",
                type=ParameterType.String,
                default_value="",
                description="Comma separated list of hosts",
                parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Default"
                )]
            ),
            CommandParameter(
                name="inputlist",
                type=ParameterType.File,
                description="List of hosts in a newline separated file",
                parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="TargetList"
                )]
            )
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=GetSharesCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class GetSharesCommand(CommandBase):
    cmd = "get-shares"
    needs_admin = False
    help_cmd = "get-shares DC1.gaia.local,FS1.gaia.local,gaia.local"
    description = "Perform an NetShareEnum on the provided hosts (Windows only)"
    version = 1
    author = "@checkymander"
    argument_class = GetSharesArguments
    browser_script = BrowserScript(script_name="get-shares", author="@checkymander")
    attackmapping = ["T1135"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )
    
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        groupName = taskData.args.get_parameter_group_name()

        if groupName == "TargetList":
            encoded_file_contents = await get_mythic_file(taskData.args.get_arg("inputlist"))
            original_file_name = await get_mythic_file_name(taskData.args.get_arg("inputlist"))
            taskData.args.add_arg("targetlist", encoded_file_contents, parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="TargetList"
                )])
            response.DisplayParams = original_file_name
        else:
            response.DisplayParams = taskData.args.get_arg("hosts")
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        resp = await process_artifact_response(task, response)
        if not isinstance(response, dict):
            return resp

        raw_entries = response.get("host_shares")
        if not raw_entries:
            return resp

        lines = raw_entries if isinstance(raw_entries, list) else str(raw_entries).splitlines()
        for entry in lines:
            record = _parse_host_shares_record(entry)
            if record is None:
                continue

            host = str(record.get("host") or "").strip()
            if not host or record.get("error"):
                continue

            disk_shares = _extract_disk_shares(record.get("shares"))
            if not disk_shares:
                continue

            fb = MythicRPCFileBrowserData(
                Host=host,
                IsFile=False,
                Permissions={},
                Name="",
                ParentPath="",
                Success=True,
                AccessTime=0,
                ModifyTime=0,
                Size=0,
                UpdateDeleted=False,
                Files=[
                    MythicRPCFileBrowserDataChildren(
                        IsFile=False,
                        Name=str(share["name"]),
                        Permissions={
                            "remark": str(share.get("remark") or ""),
                            "type": str(share.get("type", 0)),
                        },
                        AccessTime=0,
                        ModifyTime=0,
                        Size=0,
                    )
                    for share in disk_shares
                ],
            )
            await SendMythicRPCFileBrowserCreate(
                MythicRPCFileBrowserCreateMessage(TaskID=task.Task.ID, FileBrowser=fb)
            )

        return resp


def _parse_host_shares_record(entry: object) -> dict | None:
    if isinstance(entry, dict):
        return entry
    if not isinstance(entry, str) or not entry.strip():
        return None
    try:
        parsed = json.loads(entry)
    except json.JSONDecodeError:
        return None
    return parsed if isinstance(parsed, dict) else None


def _extract_disk_shares(raw_shares: object) -> list[dict]:
    if not isinstance(raw_shares, list):
        return []
    result: list[dict] = []
    for share in raw_shares:
        if not isinstance(share, dict):
            continue
        name = str(share.get("name") or "").strip()
        if not name:
            continue
        try:
            share_type = int(share.get("type", 0))
        except (TypeError, ValueError):
            continue
        if (share_type & _STYPE_MASK) == _STYPE_DISKTREE:
            result.append(share)
    return result
