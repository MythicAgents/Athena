from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class EnableUserArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="username",
                type=ParameterType.String,
                description="Required. The user name to activate/enable.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="domain",
                type=ParameterType.String,
                description="Optional. The domain/computer for the account or if not specified, defaults to local.",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("username", "domain"),
            require_args=True,
            usage="enable-user -username <username> [-domain <domain>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class EnableUserCommand(CoffCommandBase):
    cmd = "enable-user"
    needs_admin = False
    help_cmd = """
Command: enable-user
Summary: Activates (and if necessary enables) the specified user account on the target computer. 
Usage:   enable-user -username checkymander [-domain METEOR]
         username  Required. The user name to activate/enable. 
         domain    Optional. The domain/computer for the account. You must give 
                   the domain name for the user if it is a domain account.
                   
Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF"""
    description = """Activates (and if necessary enables) the specified user account on the target computer."""
    version = 1
    script_only = True
    supported_ui_features = ["T1098"]
    author = "@TrustedSec"
    argument_class = EnableUserArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        domain = taskData.args.get_arg("domain") or ""
        username = taskData.args.get_arg("username")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/enableuser",
            "enableuser.{arch}.o",
            encoded_args=[
                generateWString(domain),
                generateWString(username),
            ],
        )



    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass

