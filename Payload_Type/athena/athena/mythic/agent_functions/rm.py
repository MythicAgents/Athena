import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.path_utilities import (
    build_file_path,
    load_file_browser_dictionary,
    parse_file_path,
    strip_matching_quotes,
)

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

    def _load_dictionary_args(self, data: dict) -> None:
        load_file_browser_dictionary(self, data)
        if not (self.get_arg("file") or "").strip():
            self._normalize_parsed_path()

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"Missing path parameter.\nUsage: {RmCommand.help_cmd}")
        if not raw.startswith("{"):
            raise ValueError(f"Expected JSON object arguments.\nUsage: {RmCommand.help_cmd}")
        try:
            data = json.loads(raw)
        except json.JSONDecodeError as exc:
            raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
        if not isinstance(data, dict):
            raise ValueError("JSON arguments must be a JSON object.")
        self._load_dictionary_args(data)

    async def parse_dictionary(self, dictionary_arguments):
        self._load_dictionary_args(dictionary_arguments)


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
        return await process_artifact_response(task, response)
