from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import create_mythic_artifact
from .athena_utils.param_utilities import load_json_arguments, validate_port


class SocksStartArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="Port number on Mythic server to open for SOCKS5 (1-65535)",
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
        load_json_arguments(self, require_args=True, usage=SocksStartCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class SocksStartCommand(CommandBase):
    cmd = "socks-start"
    needs_admin = False
    script_only = False
    help_cmd = "socks-start <port>"
    description = "Start a SOCKS5 proxy on the Mythic server"
    version = 1
    author = "@checkymander"
    argument_class = SocksStartArguments
    browser_script = BrowserScript(script_name="socks", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        try:
            port = validate_port(taskData.args.get_arg("port"), "port")
        except ValueError as exc:
            response.Success = False
            response.Error = str(exc)
            return response

        resp = await SendMythicRPCProxyStartCommand(
            MythicRPCProxyStartMessage(
                TaskID=taskData.Task.ID,
                PortType="socks",
                LocalPort=port,
            )
        )

        if not resp.Success:
            error_msg = resp.Error or "Failed to start SOCKS proxy"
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
            await create_mythic_artifact(
                taskData.Task.ID,
                f"SOCKS5 proxy on port {port}",
                "Network Listen",
            )
            response.DisplayParams = f"Started SOCKS5 server on port {port}"
            response.TaskStatus = MythicStatus.Success
            response.Completed = True
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
