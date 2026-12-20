
from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class AddUserToGroupArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="username",
                type=ParameterType.String,
                description="Required. The user name to add to the group.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="groupname",
                type=ParameterType.String,
                description="Required. The group to add the user to.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Required. The target computer to perform the addition on.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        )
                    ],
            ),
            CommandParameter(
                name="domain",
                type=ParameterType.String,
                description="The domain/computer for the account. You must give the domain name for the user if it is a domain account.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=False,
                        )
                    ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("username", "groupname", "hostname", "domain"),
            require_args=True,
            usage='add-user-to-group -username <username> -groupname "<groupname>" [-hostname <host>] [-domain <domain>]',
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class AddUserToGroupCommand(CoffCommandBase):
    cmd = "add-user-to-group"
    needs_admin = False
    help_cmd = """
    Summary: Add the specified user to the group. Domain groups only!

Usage:   add-user-to-group -username checkymander -groupname "Domain Admins" [-hostname GAIA-DC] [-domain METEOR]
         username   Required. The user name to activate/enable. 
         groupname  Required. The group to add the user to.
         hostname   Optional. The target computer to perform the addition on.
         domain     Optional. The domain/computer for the account. You must give 
                    the domain name for the user if it is a domain account.
                    
Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF"""
    description = """Add the specified user to the group. Domain groups only!"""
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = AddUserToGroupArguments
    attackmapping = ["T1098"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        domain = taskData.args.get_arg("domain") or ""
        hostname = taskData.args.get_arg("hostname") or ""
        username = taskData.args.get_arg("username")
        groupname = taskData.args.get_arg("groupname")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/addusertogroup",
            "addusertogroup.{arch}.o",
            encoded_args=[
                generateWString(domain),
                generateWString(hostname),
                generateWString(username),
                generateWString(groupname),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass