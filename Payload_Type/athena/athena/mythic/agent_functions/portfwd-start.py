from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class PortfwdStartArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Local Port",
                type=ParameterType.Number,
                description="Local port to open on host where agent is running (1-65535)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination",
                type=ParameterType.String,
                description="Remote host:port to connect to when a new connection comes in",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=PortfwdStartCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class PortfwdStartCommand(DirectSubcommandBase):
    cmd = "portfwd-start"
    parent_command = "portfwd"
    needs_admin = False
    script_only = False
    help_cmd = "portfwd-start <port> <host:port>"
    description = "Start forwarding TCP connections from a local port to a remote destination"
    version = 1
    author = "@checkymander"
    argument_class = PortfwdStartArguments
    browser_script = BrowserScript(script_name="portfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        try:
            port = validate_port(taskData.args.get_arg("port"), "port")
        except ValueError as exc:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=str(exc),
            )

        destination = (taskData.args.get_arg("destination") or "").strip()
        if not destination:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="Missing destination (expected host:port).",
            )

        return self.dispatch_to_parent(
            taskData,
            "start",
            display_params=f"forwarding port {port} to {destination}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
