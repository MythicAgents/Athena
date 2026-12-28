from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class RPortFwdStartArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="lport",
                cli_name="lport",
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
                name="rhost",
                cli_name="rhost",
                display_name="Remote Host",
                type=ParameterType.String,
                description="Remote IP or hostname to forward incoming connections to",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="rport",
                cli_name="rport",
                display_name="Remote Port",
                type=ParameterType.Number,
                description="Remote port to connect to when a new connection arrives (1-65535)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=RPortFwdStartCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RPortFwdStartCommand(DirectSubcommandBase):
    cmd = "rportfwd-start"
    parent_command = "rportfwd"
    needs_admin = False
    script_only = False
    help_cmd = "rportfwd-start <lport> <rhost> <rport>"
    description = "Start a reverse port forward listener on the agent"
    version = 1
    author = "@checkymander"
    argument_class = RPortFwdStartArguments
    browser_script = BrowserScript(script_name="rportfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        rhost = (taskData.args.get_arg("rhost") or "").strip()
        if not rhost:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="Missing remote host (rhost) to forward to.",
            )

        try:
            lport = validate_port(taskData.args.get_arg("lport"), "lport")
            rport = validate_port(taskData.args.get_arg("rport"), "rport")
        except ValueError as exc:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=str(exc),
            )

        resp = await SendMythicRPCProxyStartCommand(
            MythicRPCProxyStartMessage(
                TaskID=taskData.Task.ID,
                PortType="rpfwd",
                LocalPort=lport,
                RemoteIP=rhost,
                RemotePort=rport,
            )
        )
        if not resp.Success:
            raise Exception(f"Failed to start rportfwd: {resp.Error}")

        return self.dispatch_to_parent(
            taskData,
            "start",
            remove_args=("rport", "rhost"),
            display_params=f"forward port {lport} to {rhost}:{rport}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
