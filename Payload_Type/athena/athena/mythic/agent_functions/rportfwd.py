from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port


class RPortFwdArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                choices=["start", "stop", "list"],
                default_value="start",
                description="Start, stop, or list rportfwd (prefer rportfwd-start, rportfwd-stop, rportfwd-list)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="lport",
                cli_name="lport",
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
                name="rport",
                cli_name="rport",
                display_name="Remote Port",
                type=ParameterType.Number,
                description="Remote port to connect to when a new connection comes in",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="rhost",
                cli_name="rhost",
                display_name="Remote Host",
                type=ParameterType.String,
                description="Remote IP to connect to when a new connection comes in",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=RPortFwdCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RPortFwdCommand(CommandBase):
    cmd = "rportfwd"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: rportfwd-start, rportfwd-stop, rportfwd-list

rportfwd start -lport 1234 -rhost 127.0.0.1 -rport 1234
rportfwd stop -lport 1234
rportfwd list"""
    description = "Start, stop, or list reverse port forwarding"
    version = 1
    author = "@checkymander"
    argument_class = RPortFwdArguments
    browser_script = BrowserScript(script_name="rportfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "start").strip().lower()
        if action not in ("start", "stop", "list"):
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Unknown action '{action}'. Expected start, stop, or list.",
            )

        if action == "list":
            for unused in ("lport", "rport", "rhost"):
                if taskData.args.has_arg(unused):
                    taskData.args.remove_arg(unused)
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=True,
                DisplayParams="list active reverse port forwards",
            )

        try:
            lport = validate_port(taskData.args.get_arg("lport"), "lport")
        except ValueError as exc:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=str(exc),
            )

        if action == "stop":
            resp = await SendMythicRPCProxyStopCommand(
                MythicRPCProxyStopMessage(
                    TaskID=taskData.Task.ID,
                    PortType="rpfwd",
                    Port=lport,
                )
            )
            if not resp.Success:
                raise Exception(f"Failed to stop rportfwd: {resp.Error}")

            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=True,
                DisplayParams=f"Tasked Athena to stop listening on port {lport}",
            )

        rhost = (taskData.args.get_arg("rhost") or "").strip()
        if not rhost:
            raise Exception("Missing remote host to forward to.")
        rport = validate_port(taskData.args.get_arg("rport"), "rport")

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

        taskData.args.remove_arg("rport")
        taskData.args.remove_arg("rhost")
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"Tasked Athena to forward port {lport} to {rhost}:{rport}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
