from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import extract_link_info, parse_cli_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class SmbUnlinkArguments(TaskArguments):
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
                name="pipename",
                cli_name="pipename",
                display_name="Pipe Name",
                type=ParameterType.String,
                description="(Optional) Pipe name to narrow down which link to remove",
                default_value="",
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
        parse_cli_arguments(self, ("hostname", "pipename"))

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class SmbUnlinkCommand(DirectSubcommandBase):
    cmd = "smb-unlink"
    parent_command = "p2p-smb"
    needs_admin = False
    script_only = False
    help_cmd = "smb-unlink [hostname|link_id] [pipename]"
    description = "Unlink a peer SMB Athena agent"
    version = 1
    author = "@checkymander"
    argument_class = SmbUnlinkArguments
    browser_script = BrowserScript(script_name="p2p-smb", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Link Info":
            link_id, hostname, pipename = extract_link_info(taskData.args.get_arg("link_info"))
            extra_params = {
                "link_id": link_id,
                "hostname": hostname,
                "pipename": pipename,
            }
            remove_args = ("link_info",)
        else:
            link_id = (taskData.args.get_arg("link_id") or "").strip()
            hostname = (taskData.args.get_arg("hostname") or "").strip()
            pipename = (taskData.args.get_arg("pipename") or "").strip()

        if link_id:
            display = f"unlink {link_id}"
        elif hostname and pipename:
            display = f"unlink from {hostname} with pipe {pipename}"
        elif hostname:
            display = f"unlink from {hostname}"
        elif pipename:
            display = f"unlink pipe {pipename}"
        else:
            display = "unlink active SMB link"

        return self.dispatch_to_parent(
            taskData,
            "unlink",
            params=extra_params,
            remove_args=remove_args,
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
