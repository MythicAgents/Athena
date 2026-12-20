from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class VssEnumArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Hostname to enumerate the vss snapshots on",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="sharename",
                type=ParameterType.String,
                description="Share to enumerate vss snapshots on",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("hostname", "sharename"),
            require_args=True,
            usage="vss-enum -hostname <myHost> [-sharename <myShare>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)



    

class VssEnumCommand(CoffCommandBase):
    cmd = "vss-enum"
    needs_admin = False
    help_cmd = """
    If the target machine has volume snapshots this command will list there timestamps
This command will likely only work on windows server 2012 + with specific configurations
see https://techcommunity.microsoft.com/t5/storage-at-microsoft/vss-for-smb-file-shares/ba-p/425726 for more info

Usage: vss-enum -hostname myHost [-sharename myShare]

sharename defaults to C$ if not specified

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Situational-Awareness-BOF/"""
    description = "Enumerate snapshots on a remote machine"
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = VssEnumArguments
    attackmapping = ["T1490"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_bofs/vssenum",
            "vssenum.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname")),
                generateWString(taskData.args.get_arg("sharename") or "C$"),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
