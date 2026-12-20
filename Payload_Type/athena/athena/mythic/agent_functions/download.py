import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import _tokenize_cli, parse_cli_arguments
from .athena_utils.path_utilities import (
    build_file_path,
    load_file_browser_dictionary,
    parse_file_path,
    strip_matching_quotes,
)

_DOWNLOAD_FLAGS = frozenset({"-path", "--path", "-host", "--host", "-chunk_size", "--chunk_size"})


def _contains_known_flag(command_line: str) -> bool:
    try:
        tokens = _tokenize_cli(command_line)
    except ValueError:
        tokens = [(part, False) for part in command_line.split()]
    for token, was_quoted in tokens:
        if was_quoted:
            continue
        flag_name = token.split("=", 1)[0].lower()
        if flag_name in _DOWNLOAD_FLAGS:
            return True
    return False


def _parse_chunk_size(raw_value) -> int:
    if raw_value is None:
        return 0
    if isinstance(raw_value, bool) or isinstance(raw_value, float):
        raise ValueError(f"Invalid chunk_size value: {raw_value!r}.")
    if isinstance(raw_value, str):
        stripped = raw_value.strip()
        if not stripped:
            return 0
        raw_value = stripped
    try:
        return int(raw_value)
    except (ValueError, TypeError) as exc:
        raise ValueError(f"Invalid chunk_size value: {raw_value!r}.") from exc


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

    def _load_dictionary_args(self, data: dict) -> None:
        load_file_browser_dictionary(self, data)
        if "chunk_size" in data:
            self.add_arg("chunk_size", _parse_chunk_size(data["chunk_size"]))
        if not (self.get_arg("host") or "").strip() and not (self.get_arg("file") or "").strip():
            self._normalize_parsed_path()

    async def parse_arguments(self):
        source = (self.command_line or self.raw_command_line or "").strip()
        if not source:
            raise ValueError(f"Missing path parameter.\nUsage: {DownloadCommand.help_cmd}")
        if source.startswith("{"):
            try:
                data = json.loads(source)
            except json.JSONDecodeError:
                data = None
            if isinstance(data, dict):
                self._load_dictionary_args(data)
                return

        if _contains_known_flag(source):
            if not self.command_line:
                self.command_line = source
            parse_cli_arguments(
                self,
                ("path", "host"),
                require_args=True,
                usage=DownloadCommand.help_cmd,
            )
            self._normalize_parsed_path()
            if not (self.get_arg("path") or "").strip():
                raise ValueError(f"Missing path parameter.\nUsage: {DownloadCommand.help_cmd}")
            return

        cleaned_source = strip_matching_quotes(source)
        if not cleaned_source:
            raise ValueError(f"Missing path parameter.\nUsage: {DownloadCommand.help_cmd}")

        host, folder_path, file_name = parse_file_path(cleaned_source)
        combined_path = build_file_path(None, folder_path, file_name, is_windows=True if host else None)
        self.add_arg("path", combined_path)
        if host:
            self.add_arg("host", host)

    async def parse_dictionary(self, dictionary_arguments):
        self._load_dictionary_args(dictionary_arguments)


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
