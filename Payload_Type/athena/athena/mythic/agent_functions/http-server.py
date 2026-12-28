from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.param_utilities import load_json_arguments, validate_port
from .athena_utils.mythicrpc_utilities import get_mythic_file, get_mythic_file_name, process_artifact_response


class HttpServerArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                description="Action to perform (prefer http-server-start, http-server-host, http-server-list, http-server-stop)",
                choices=[
                    "start",
                    "list",
                    "stop",
                ],
                default_value="start",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="Local port to open on host where agent is running",
                default_value=8080,
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="fileName",
                cli_name="filename",
                display_name="File Name",
                type=ParameterType.String,
                description="Name of the file when hosting",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Host a File",
                    )
                ],
            ),
            CommandParameter(
                name="file",
                cli_name="file",
                display_name="File",
                type=ParameterType.File,
                description="File to host",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Host a File",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=HttpServerCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class HttpServerCommand(CommandBase):
    cmd = "http-server"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: http-server-start, http-server-host, http-server-list, http-server-stop

http-server start [port]
http-server list
http-server stop"""
    description = "Starts and manages an in-memory HTTP Server"
    version = 1
    author = "@checkymander"
    argument_class = HttpServerArguments
    browser_script = BrowserScript(script_name="http-server", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

        if taskData.args.get_parameter_group_name() == "Host a File":
            file_id = taskData.args.get_arg("file")
            file_name = (taskData.args.get_arg("fileName") or "").strip().lstrip("/")
            if not file_name:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error="fileName is required.",
                )
            encoded_file_contents = await get_mythic_file(file_id)
            original_file_name = await get_mythic_file_name(file_id)
            group_info = [ParameterGroupInfo(group_name="Host a File", required=True)]
            taskData.args.parameter_group_name = "Host a File"
            taskData.args.remove_arg("file")
            taskData.args.add_arg("fileName", file_name, parameter_group_info=group_info)
            taskData.args.add_arg("fileContents", encoded_file_contents, parameter_group_info=group_info)
            taskData.args.add_arg("action", "host", parameter_group_info=group_info)
            response.DisplayParams = f"host {original_file_name} at /{file_name}"
        else:
            action = (taskData.args.get_arg("action") or "").strip().lower()
            if action == "start":
                try:
                    port = validate_port(taskData.args.get_arg("port"), "port")
                except ValueError as exc:
                    return PTTaskCreateTaskingMessageResponse(
                        TaskID=taskData.Task.ID,
                        Success=False,
                        Error=str(exc),
                    )
                response.DisplayParams = f"start on port {port}"
            else:
                response.DisplayParams = action

        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
