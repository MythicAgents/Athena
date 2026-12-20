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

_RM_FLAGS = ("-path", "--path", "-host", "--host")


def _has_known_flag(command_line: str) -> bool:
    tokens = command_line.lower().split()
    return any(token.split("=", 1)[0] in _RM_FLAGS for token in tokens)


class RmArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="Path",
                display_name="Directory of File",
                type=ParameterType.String,
                description="The full path of the file to remove on the specified host",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                    ),
                ],
            ),
            CommandParameter(
                name="host",
                cli_name="Host",
                display_name="Host",
                type=ParameterType.String,
                description="Computer from which to remove the file.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                    ),
                ],
            ),
        ]

    def _normalize_parsed_path(self) -> None:
        raw_path = self.get_arg("path")
        raw_host = (self.get_arg("host") or "").strip()
        cleaned = strip_matching_quotes(str(raw_path)) if raw_path is not None else ""
        if not raw_host and cleaned.startswith("\\\\"):
            host, folder_path, file_name = parse_file_path(cleaned)
            combined_path = build_file_path(None, folder_path, file_name, is_windows=True)
            if not combined_path:
                raise ValueError(f"Missing path parameter.\nUsage: {RmCommand.help_cmd}")
            self.add_arg("path", combined_path)
            if host:
                self.add_arg("host", host)
            return
        if not cleaned:
            raise ValueError(f"Missing path parameter.\nUsage: {RmCommand.help_cmd}")
        self.add_arg("path", cleaned)
        if raw_host:
            self.add_arg("host", raw_host)

    async def parse_arguments(self):
        source = (self.command_line or self.raw_command_line or "").strip()
        if not source:
            raise ValueError(f"Missing path parameter.\nUsage: {RmCommand.help_cmd}")
        if source.startswith("{"):
            load_file_browser_dictionary(self, json.loads(source))
            return

        if _has_known_flag(source):
            if not (self.command_line or "").strip():
                self.command_line = source
            parse_cli_arguments(
                self,
                ("path", "host"),
                require_args=True,
                usage=RmCommand.help_cmd,
            )
            self._normalize_parsed_path()
            return

        host, folder_path, file_name = parse_file_path(source)
        combined_path = build_file_path(None, folder_path, file_name, is_windows=True if host else None)
        if not combined_path:
            raise ValueError(f"Missing path parameter.\nUsage: {RmCommand.help_cmd}")
        self.add_arg("path", combined_path)
        if host:
            self.add_arg("host", host)

    async def parse_dictionary(self, dictionary_arguments):
        load_file_browser_dictionary(self, dictionary_arguments)


class RmCommand(CommandBase):
    cmd = "rm"
    needs_admin = False
    help_cmd = "rm [path]"
    description = "Remove a file or directory"
    version = 1
    supported_ui_features = ["file_browser:remove"]
    author = "@checkymander"
    attackmapping = ["T1070.004", "T1565"]
    argument_class = RmArguments
    browser_script = BrowserScript(script_name="rm", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        host = taskData.args.get_arg("host")
        path = taskData.args.get_arg("path") or ""
        file_name = taskData.args.get_arg("file") or ""
        display_path = build_file_path(None, path, file_name, is_windows=True if host else None) if file_name else path
        response.DisplayParams = f"-Path {display_path}"
        if host:
            response.DisplayParams += f" -Host {host}"
        else:
            taskData.args.remove_arg("host")
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
