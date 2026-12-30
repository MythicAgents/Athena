from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import extract_tcp_connection_info, load_json_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class TcpLinkArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                cli_name="hostname",
                display_name="Hostname",
                type=ParameterType.String,
                description="Hostname or IP of the target TCP Athena agent",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="TCP port the target Athena agent is listening on",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="connection_info",
                cli_name="connection_info",
                display_name="Connection Info",
                type=ParameterType.ConnectionInfo,
                description="Select an existing TCP Athena payload/host from Mythic",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Mythic Link",
                        ui_position=0,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=TcpLinkCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class TcpLinkCommand(DirectSubcommandBase):
    cmd = "tcp-link"
    parent_command = "tcp"
    needs_admin = False
    script_only = False
    help_cmd = "tcp-link <hostname> <port>"
    description = "Link to a peer TCP Athena agent over a TCP socket"
    version = 1
    author = "@checkymander"
    argument_class = TcpLinkArguments
    browser_script = BrowserScript(script_name="tcp", author="@checkymander")
    attackmapping = ["T1572"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows, SupportedOS.Linux, SupportedOS.MacOS],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Mythic Link":
            try:
                hostname, port = extract_tcp_connection_info(taskData.args.get_arg("connection_info"))
            except ValueError as exc:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error=str(exc),
                )
            extra_params = {"hostname": hostname, "port": port}
            remove_args = ("connection_info",)
        else:
            hostname = (taskData.args.get_arg("hostname") or "").strip()
            raw_port = taskData.args.get_arg("port")
            try:
                # Validate the raw value (rejecting floats like 40000.5) and write the
                # canonical int back into taskData.args so the C# payload receives it.
                port = validate_port(raw_port, "port")
            except (TypeError, ValueError) as exc:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error=str(exc),
                )
            taskData.args.set_arg("port", port)

        if not hostname:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="Both hostname and port are required to establish a TCP link.",
            )

        return self.dispatch_to_parent(
            taskData,
            "link",
            params=extra_params,
            remove_args=remove_args,
            display_params=f"link to {hostname}:{port}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
