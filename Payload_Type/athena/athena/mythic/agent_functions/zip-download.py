from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


class ZipDlArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="source",
                cli_name="source",
                display_name="Source Directory",
                type=ParameterType.String,
                description="Source directory to zip and download",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=0, group_name="Default")],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination Path",
                type=ParameterType.String,
                description="(Optional) Disk staging path; if provided, zip is written to disk before download",
                default_value="",
                parameter_group_info=[ParameterGroupInfo(required=False, ui_position=1, group_name="Default")],
            ),
            CommandParameter(
                name="force",
                cli_name="force",
                display_name="Force In-Memory",
                type=ParameterType.Boolean,
                description="Force in-memory storage of zip files larger than 1 GB",
                default_value=False,
                parameter_group_info=[ParameterGroupInfo(required=False, ui_position=2, group_name="Default")],
            ),
            CommandParameter(
                name="cleanup",
                cli_name="cleanup",
                display_name="Cleanup Staged File",
                type=ParameterType.Boolean,
                description="Delete staged zip file from disk after download completes or fails",
                default_value=False,
                parameter_group_info=[ParameterGroupInfo(required=False, ui_position=3, group_name="Default")],
            ),
            CommandParameter(
                name="chunk_size",
                cli_name="chunk_size",
                display_name="Chunk Size",
                type=ParameterType.Number,
                description="(Optional) Override chunk size in bytes for this download (0 uses agent default)",
                default_value=0,
                parameter_group_info=[ParameterGroupInfo(required=False, ui_position=4, group_name="Default")],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=ZipDlCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ZipDlCommand(CommandBase):
    cmd = "zip-download"
    needs_admin = False
    help_cmd = """
Download a directory as a zip file in memory (under 1 GB):
zip-download /path/to/folder

Download a large directory by staging to disk first (with optional cleanup):
zip-download /path/to/folder /tmp/stage.zip -cleanup true

Force in-memory zipping over 1 GB:
zip-download /path/to/folder -force true
"""
    description = "Zip a directory and download it to Mythic"
    version = 1
    author = "@checkymander"
    argument_class = ZipDlArguments
    attackmapping = ["T1560.001", "T1041"]
    browser_script = BrowserScript(script_name="zip-download", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        source = taskData.args.get_arg("source") or ""
        destination = (taskData.args.get_arg("destination") or "").strip()
        if destination:
            taskData.args.add_arg("write", True, type=ParameterType.Boolean)
            cleanup = bool(taskData.args.get_arg("cleanup"))
            display = f"{source} (staged at {destination}{', auto-cleanup' if cleanup else ''})"
        else:
            display = source
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
