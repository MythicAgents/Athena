from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generate32bitInt
from ..athena_utils.cli_parser import parse_cli_arguments

class OfficeTokensArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="pid",
                type=ParameterType.Number,
                description="Required: The pid of the process to search for tokens",
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("pid",),
            require_args=True,
            usage="office-tokens -pid <pid>",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class OfficeTokensCommand(CoffCommandBase):
    cmd = "office-tokens"
    needs_admin = False
    help_cmd = """office-tokens -pid 1234
    
Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = "Searches memory for Office JWT Access Tokens"
    version = 1
    script_only = True
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_upload_file = False
    is_remove_file = False
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = OfficeTokensArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        pid = taskData.args.get_arg("pid")
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/office_tokens",
            "office_tokens.{arch}.o",
            encoded_args=[generate32bitInt(pid)],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass

