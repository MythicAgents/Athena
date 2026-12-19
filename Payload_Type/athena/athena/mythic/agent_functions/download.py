import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.path_utilities import (
    build_file_path,
    load_file_browser_dictionary,
    parse_file_path,
)


class DownloadArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Path to file to download.",
                type=ParameterType.String,
                description="File to download.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="host",
                cli_name="host",
                display_name="Host",
                type=ParameterType.String,
                description="Remote host to download from (Windows UNC).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        source = (self.command_line or self.raw_command_line or "").strip()
        if not source:
            raise ValueError(f"Missing path parameter.\nUsage: {DownloadCommand.help_cmd}")
        if source.startswith("{"):
            load_file_browser_dictionary(self, json.loads(source))
            return

        host, folder_path, file_name = parse_file_path(source)
        combined_path = build_file_path(None, folder_path, file_name, is_windows=True if host else None)
        self.add_arg("path", combined_path)
        if host:
            self.add_arg("host", host)

    async def parse_dictionary(self, dictionary_arguments):
        load_file_browser_dictionary(self, dictionary_arguments)


class DownloadCommand(CommandBase):
    cmd = "download"
    needs_admin = False
    help_cmd = "download [path/to/file]"
    description = "Download a file off the target system."
    version = 1
    supported_ui_features = ["file_browser:download"]
    author = "@checkymander"
    argument_class = DownloadArguments
    attackmapping = ["T1020", "T1030", "T1041"]
    browser_script = BrowserScript(script_name="download", author="@its_a_feature_")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        host = taskData.args.get_arg("host")
        path = taskData.args.get_arg("path") or ""
        file_name = taskData.args.get_arg("file") or ""
        display_path = build_file_path(None, path, file_name) if file_name else path
        response.DisplayParams = f"{display_path} on {host}" if host else display_path
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
