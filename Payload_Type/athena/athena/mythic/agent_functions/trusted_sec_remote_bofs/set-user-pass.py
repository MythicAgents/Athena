from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class SetUserPassArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="username",
                type=ParameterType.String,
                description="Required. The target username.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="password",
                type=ParameterType.String,
                description="Required. The new password. The password must meet GPO requirements",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="domain",
                type=ParameterType.String,
                description="Optional. The domain/computer for the account. You must give the domain name for the user if it is a domain account.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        )
                    ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("username", "password", "domain"),
            require_args=True,
            usage="set-user-pass -username <username> -password <password> [-domain <domain>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)
    

class SetUserPassCommand(CoffCommandBase):
    cmd = "set-user-pass"
    needs_admin = False
    help_cmd = """
Summary: Sets the password for the specified user account on the target computer. 
Usage:   set-user-pass -username checkymander -password P@ssw0rd! -domain METEOR
        username  Required. The user name to activate/enable. 
        password  Required. The new password. The password must meet GPO 
                    requirements.
        domain    Required. The domain/computer for the account. You must give 
                    the domain name for the user if it is a domain account.

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = "Sets the password for the specified user account on the target computer. "
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = SetUserPassArguments
    attackmapping = ["T1098"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/setuserpass",
            "setuserpass.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("domain") or ""),
                generateWString(taskData.args.get_arg("username")),
                generateWString(taskData.args.get_arg("password")),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
