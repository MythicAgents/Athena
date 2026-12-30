from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.param_utilities import extract_tcp_link_info, load_json_arguments, validate_port
from .athena_utils.plugin_utilities import DirectSubcommandBase


class TcpUnlinkArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="link_info",
                cli_name="link_info",
                display_name="Active Link",
                type=ParameterType.LinkInfo,
                description="Select an active linked callback from Mythic",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Link Info",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="hostname",
                cli_name="hostname",
                display_name="Hostname / Target",
                type=ParameterType.String,
                description="Hostname, link ID, or linked agent UUID to unlink (optional if only one link exists)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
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
                description="(Optional) Port to narrow down which link to remove",
                default_value=0,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="link_id",
                cli_name="link_id",
                display_name="Link ID",
                type=ParameterType.String,
                description="(Optional) Explicit link ID or linked agent UUID to unlink",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class TcpUnlinkCommand(DirectSubcommandBase):
    cmd = "tcp-unlink"
    parent_command = "tcp"
    needs_admin = False
    script_only = False
    help_cmd = "tcp-unlink [hostname|link_id] [port]"
    description = "Unlink a peer TCP Athena agent"
    version = 1
    author = "@checkymander"
    argument_class = TcpUnlinkArguments
    browser_script = BrowserScript(script_name="tcp", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows, SupportedOS.Linux, SupportedOS.MacOS],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Link Info":
            link_id, hostname, port = extract_tcp_link_info(taskData.args.get_arg("link_info"))
            extra_params = {
                "link_id": link_id,
                "hostname": hostname,
                "port": port,
            }
            remove_args = ("link_info",)
        else:
            link_id = (taskData.args.get_arg("link_id") or "").strip()
            hostname = (taskData.args.get_arg("hostname") or "").strip()
            raw_port = taskData.args.get_arg("port")
            port = 0
            if raw_port is not None and str(raw_port).strip() != "":
                try:
                    port = int(str(raw_port).strip())
                except (TypeError, ValueError) as exc:
                    return PTTaskCreateTaskingMessageResponse(
                        TaskID=taskData.Task.ID,
                        Success=False,
                        Error=f"Invalid port: expected an integer between 1 and 65535. ({exc})",
                    )

            # Reject negative ports (e.g. -1) that the agent treats as <= 0
            # ("unspecified") and unlinks the active peer.
            if port != 0:
                try:
                    port = validate_port(port, "port")
                except (TypeError, ValueError) as exc:
                    return PTTaskCreateTaskingMessageResponse(
                        TaskID=taskData.Task.ID,
                        Success=False,
                        Error=str(exc),
                    )
                taskData.args.set_arg("port", port)

        if link_id:
            display = f"unlink {link_id}"
        elif hostname and port > 0:
            display = f"unlink from {hostname}:{port}"
        elif hostname:
            display = f"unlink from {hostname}"
        elif port > 0:
            display = f"unlink port {port}"
        else:
            display = "unlink active TCP link"

        return self.dispatch_to_parent(
            taskData,
            "unlink",
            params=extra_params,
            remove_args=remove_args,
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
