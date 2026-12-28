from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port


class PortfwdArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                choices=["start", "stop"],
                default_value="start",
                description="Start or stop portfwd (prefer portfwd-start and portfwd-stop)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Local Port",
                type=ParameterType.Number,
                description="Local port to open on host where agent is running",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination",
                type=ParameterType.String,
                default_value="",
                description="Remote host:port to connect to when a new connection comes in",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=PortfwdCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class PortfwdCommand(CommandBase):
    cmd = "portfwd"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: portfwd-start, portfwd-stop

portfwd start <port> <host:port>
portfwd stop
portfwd <port> <host:port>"""
    description = "Start or stop forwarding TCP connections from a local port to a remote destination"
    version = 1
    author = "@checkymander"
    argument_class = PortfwdArguments
    browser_script = BrowserScript(script_name="portfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "start").strip().lower()
        if action not in ("start", "stop"):
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Unknown action '{action}'. Expected start or stop.",
            )

        if action == "stop":
            for unused in ("port", "destination"):
                if taskData.args.has_arg(unused):
                    taskData.args.remove_arg(unused)
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=True,
                DisplayParams="stop port forwarding",
            )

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

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"forwarding port {port} to {destination}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
