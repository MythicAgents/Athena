from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateString
from ..athena_utils.cli_parser import parse_cli_arguments


class ScDeleteArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="servicename",
                type=ParameterType.String,
                description="Required. The name of the service to start.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Optional. The target system (local system if not specified)",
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
            ("servicename", "hostname"),
            require_args=True,
            usage="sc-delete -servicename <name> [-hostname <host>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class ScDeleteCommand(CoffCommandBase):
    cmd = "sc-delete"
    needs_admin = False
    help_cmd = """
    Command: sc-delete 
Summary: This command deletes the specified service on the target host.
Usage:   sc-delete -servicename myService -hostname GAIA-DC
         sc-delete -servicename myService
         servicename  Required. The name of the service to delete.
         hostname Optional. The host to connect to and run the commnad on. The
                  local system is targeted if a hostname is not specified.

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = """This command deletes the specified service on the target host."""
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = ScDeleteArguments
    attackmapping = ["T1543.003"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/sc_delete",
            "sc_delete.{arch}.o",
            encoded_args=[
                generateString(taskData.args.get_arg("hostname") or ""),
                generateString(taskData.args.get_arg("servicename")),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
