from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import get_mythic_file_name
from .athena_utils.path_utilities import strip_matching_quotes


class UploadArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="file",
                cli_name="new-file",
                display_name="File to upload",
                type=ParameterType.File,
                description="Select new file to upload",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Upload directory",
                type=ParameterType.String,
                description="Provide the directory where the file will be written",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="filename",
                cli_name="filename",
                display_name="Upload filename",
                type=ParameterType.String,
                default_value="",
                description="(Optional) Destination filename; defaults to the uploaded file's original name",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="host",
                cli_name="host",
                display_name="Host",
                type=ParameterType.String,
                description="(Optional) Remote Windows host to upload to over UNC",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3,
                    )
                ],
            ),
            CommandParameter(
                name="chunk_size",
                cli_name="chunk_size",
                display_name="Chunk Size",
                type=ParameterType.Number,
                default_value=0,
                description="(Optional) Override chunk size in bytes for this upload (0 uses agent default).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=4,
                    )
                ],
            ),
        ]

    def _clean_args(self) -> None:
        remote_path = self.get_arg("path")
        if remote_path is not None:
            self.add_arg("path", strip_matching_quotes(str(remote_path)))
        filename = self.get_arg("filename")
        if filename is not None:
            self.add_arg("filename", strip_matching_quotes(str(filename)))
        host = self.get_arg("host")
        if host is not None:
            self.add_arg("host", str(host).strip())

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError("Require arguments.")
        if not raw.startswith("{"):
            raise ValueError("Require JSON blob, but got raw command line.")
        self.load_args_from_json_string(raw)
        self._clean_args()

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        self._clean_args()


class UploadCommand(CommandBase):
    cmd = "upload"
    needs_admin = False
    help_cmd = "upload"
    description = "Upload a file to the target machine by selecting a file from your computer."
    version = 1
    supported_ui_features = ["file_browser:upload"]
    author = "@checkymander"
    attackmapping = ["T1132", "T1030", "T1105"]
    argument_class = UploadArguments
    browser_script = BrowserScript(script_name="upload", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        original_file_name = await get_mythic_file_name(taskData.args.get_arg("file"))
        path = taskData.args.get_arg("path") or "."
        filename = (taskData.args.get_arg("filename") or "").strip() or original_file_name
        taskData.args.add_arg("filename", filename)
        host = (taskData.args.get_arg("host") or "").strip()
        if host:
            response.DisplayParams = f"Uploading {original_file_name} to {path} as {filename} on {host}"
        else:
            response.DisplayParams = f"Uploading {original_file_name} to {path} as {filename}"
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
