from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class RPortFwdStopArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="lport",
                cli_name="lport",
                display_name="Local Port",
                type=ParameterType.Number,
                description="Local port of the active rportfwd listener to stop (1-65535)",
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
        parse_cli_arguments(
            self,
            ("lport",),
            require_args=True,
            usage=RPortFwdStopCommand.help_cmd,
        )

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RPortFwdStopCommand(DirectSubcommandBase):
    cmd = "rportfwd-stop"
    parent_command = "rportfwd"
    needs_admin = False
    script_only = False
    help_cmd = "rportfwd-stop <lport>"
    description = "Stop an active reverse port forward listener on the agent"
    version = 1
    author = "@checkymander"
    argument_class = RPortFwdStopArguments
    browser_script = BrowserScript(script_name="rportfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        try:
            lport = validate_port(taskData.args.get_arg("lport"), "lport")
        except ValueError as exc:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=str(exc),
            )

        resp = await SendMythicRPCProxyStopCommand(
            MythicRPCProxyStopMessage(
                TaskID=taskData.Task.ID,
                PortType="rpfwd",
                Port=lport,
            )
        )
        if not resp.Success:
            raise Exception(f"Failed to stop rportfwd: {resp.Error}")

        return self.dispatch_to_parent(
            taskData,
            "stop",
            display_params=f"stop listening on port {lport}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
