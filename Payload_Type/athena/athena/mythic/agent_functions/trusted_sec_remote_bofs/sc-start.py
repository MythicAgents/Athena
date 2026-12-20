from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateString
from ..athena_utils.cli_parser import parse_cli_arguments

class ScStartArguments(TaskArguments):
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
            ("servicename", "hostname"),
            require_args=True,
            usage="sc-start -servicename <name> [-hostname <host>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)    

class ScStartCommand(CoffCommandBase):
    cmd = "sc-start"
    needs_admin = False
    help_cmd = """
Summary: This command starts the specified service on the target host.
Usage:   sc-start -servicename myService -hostname GAIA-DC
         sc-start -serviceName myService
         servicename  Required. The name of the service to start.
         hostname Optional. The host to connect to and run the command on. The
                  local system is targeted if a HOSTNAME is not specified. 
    
Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = """This command starts the specified service on the target host."""
    version = 1
    script_only = True
    supported_ui_features = ["T1543.003"]
    author = "@TrustedSec"
    argument_class = ScStartArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/sc_start",
            "sc_start.{arch}.o",
            encoded_args=[
                generateString(taskData.args.get_arg("hostname") or ""),
                generateString(taskData.args.get_arg("servicename")),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
