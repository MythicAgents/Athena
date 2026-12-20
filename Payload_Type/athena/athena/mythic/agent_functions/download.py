import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.path_utilities import (
    build_file_path,
    load_file_browser_dictionary,
    parse_file_path,
    strip_matching_quotes,
)

_DOWNLOAD_FLAGS = ("-path", "--path", "-host", "--host", "-chunk_size", "--chunk_size")


def _starts_with_known_flag(command_line: str) -> bool:
    first_token = command_line.split(None, 1)[0].lower()
    flag_name = first_token.split("=", 1)[0]
    return flag_name in _DOWNLOAD_FLAGS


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
            CommandParameter(
                name="chunk_size",
                cli_name="chunk_size",
                display_name="Chunk Size",
                type=ParameterType.Number,
                default_value=0,
                description="(Optional) Override chunk size in bytes for this download (0 uses agent default).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    ),
                ],
            ),
        ]

    def _normalize_parsed_path(self) -> None:
        raw_path = self.get_arg("path")
        raw_host = (self.get_arg("host") or "").strip()
        if not raw_path:
            return
        cleaned = strip_matching_quotes(str(raw_path))
        if not raw_host and cleaned.startswith("\\\\"):
            host, folder_path, file_name = parse_file_path(cleaned)
            combined_path = build_file_path(None, folder_path, file_name, is_windows=True)
            self.add_arg("path", combined_path)
            if host:
                self.add_arg("host", host)
        else:
            self.add_arg("path", cleaned)
            if raw_host:
                self.add_arg("host", raw_host)

    async def parse_arguments(self):
        source = (self.command_line or self.raw_command_line or "").strip()
        if not source:
            raise ValueError(f"Missing path parameter.\nUsage: {DownloadCommand.help_cmd}")
        if source.startswith("{"):
            data = json.loads(source)
            load_file_browser_dictionary(self, data)
            if "chunk_size" in data and data["chunk_size"] is not None:
                self.add_arg("chunk_size", int(data["chunk_size"]))
            return

        if _starts_with_known_flag(source):
            parse_cli_arguments(
                self,
                ("path", "host"),
                require_args=True,
                usage=DownloadCommand.help_cmd,
            )
            self._normalize_parsed_path()
            return

        host, folder_path, file_name = parse_file_path(source)
        combined_path = build_file_path(None, folder_path, file_name, is_windows=True if host else None)
        self.add_arg("path", combined_path)
        if host:
            self.add_arg("host", host)

    async def parse_dictionary(self, dictionary_arguments):
        load_file_browser_dictionary(self, dictionary_arguments)
        if "chunk_size" in dictionary_arguments and dictionary_arguments["chunk_size"] is not None:
            self.add_arg("chunk_size", int(dictionary_arguments["chunk_size"]))


class DownloadCommand(CommandBase):
    cmd = "download"
    needs_admin = False
    help_cmd = "download [path/to/file] | download -path [path/to/file] [-host HOST] [-chunk_size BYTES]"
    description = "Download a file off the target system."
    version = 1
    supported_ui_features = ["file_browser:download"]
    author = "@checkymander"
    argument_class = DownloadArguments
    attackmapping = ["T1020", "T1030", "T1041"]
    browser_script = BrowserScript(script_name="download", author="@checkymander")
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
