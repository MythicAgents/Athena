from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class HttpServerStartArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="Local port to listen on (1-65535)",
                default_value=8080,
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class HttpServerStartCommand(DirectSubcommandBase):
    cmd = "http-server-start"
    parent_command = "http-server"
    needs_admin = False
    script_only = False
    help_cmd = "http-server-start [port]"
    description = "Start an in-memory HTTP server on the target host"
    version = 1
    author = "@checkymander"
    argument_class = HttpServerStartArguments
    browser_script = BrowserScript(script_name="http-server", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        port = taskData.args.get_arg("port")
        try:
            validated_port = validate_port(port, "port")
        except ValueError as exc:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=str(exc),
            )

        return self.dispatch_to_parent(
            taskData,
            "start",
            display_params=f"start HTTP server on port {validated_port}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
