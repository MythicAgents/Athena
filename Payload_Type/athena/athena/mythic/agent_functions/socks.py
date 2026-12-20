from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.cli_parser import parse_cli_arguments, validate_port


def _looks_like_port_token(token: str) -> bool:
    stripped = token.strip()
    if stripped.startswith("-"):
        return stripped[1:].isdigit()
    return stripped.isdigit()


class SocksArguments(TaskArguments):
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
                description="Start or stop SOCKS5 proxy (prefer socks-start and socks-stop)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="Port number on Mythic server for SOCKS5 proxy",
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
        raw = (self.command_line or "").strip()
        positional_names = ("action", "port")
        if raw and not raw.startswith("{"):
            first_token = raw.split(None, 1)[0]
            if _looks_like_port_token(first_token):
                positional_names = ("port",)
        parse_cli_arguments(
            self,
            positional_names,
            require_args=True,
            usage=SocksCommand.help_cmd,
        )

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class SocksCommand(CommandBase):
    cmd = "socks"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: socks-start, socks-stop

socks start <port>
socks stop <port>
socks <port>"""
    description = "Start or stop a SOCKS5 proxy"
    version = 1
    author = "@checkymander"
    argument_class = SocksArguments
    browser_script = BrowserScript(script_name="socks", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        action = (taskData.args.get_arg("action") or "start").strip().lower()
        if action not in ("start", "stop"):
            response.Success = False
            response.Error = f"Unknown action '{action}'. Expected start or stop."
            return response

        try:
            port = validate_port(taskData.args.get_arg("port"), "port")
        except ValueError as exc:
            response.Success = False
            response.Error = str(exc)
            return response

        if action == "stop":
            resp = await SendMythicRPCProxyStopCommand(
                MythicRPCProxyStopMessage(
                    TaskID=taskData.Task.ID,
                    PortType="socks",
                    Port=port,
                )
            )
            failure_default = "Failed to stop SOCKS proxy"
            success_display = f"Stopped SOCKS5 server on port {port}"
        else:
            resp = await SendMythicRPCProxyStartCommand(
                MythicRPCProxyStartMessage(
                    TaskID=taskData.Task.ID,
                    PortType="socks",
                    LocalPort=port,
                )
            )
            failure_default = "Failed to start SOCKS proxy"
            success_display = f"Started SOCKS5 server on port {port}"

        if not resp.Success:
            error_msg = resp.Error or failure_default
            response.Success = False
            response.Error = error_msg
            response.TaskStatus = MythicStatus.Error
            response.Stderr = error_msg
            response.Completed = True
            await SendMythicRPCResponseCreate(
                MythicRPCResponseCreateMessage(
                    TaskID=taskData.Task.ID,
                    Response=error_msg.encode(),
                )
            )
        else:
            response.DisplayParams = success_display
            response.TaskStatus = MythicStatus.Success
            response.Completed = True
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
