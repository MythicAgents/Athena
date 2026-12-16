from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString

class AskCredsArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="reason",
                type=ParameterType.String,
                description="The reason to indicate to the user for the password request",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
            else:
                self.add_arg("reason", self.command_line)
        else:
            raise ValueError("Missing arguments")



    

class AskCredsCommand(CoffCommandBase):
    cmd = "ask-creds"
    needs_admin = False
    help_cmd = """ask-creds <reason>
    
Credit: The Outflank team for the original BOF - https://github.com/outflanknl/C2-Tool-Collection    """
    description = "Ask for credentials from the user."
    version = 1
    script_only = True
    supported_ui_features = []
    author = "Cornelis de Plaa (@Cn33liz)"
    argument_class = AskCredsArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        reason = taskData.args.get_arg("reason")
        encoded_args = [generateWString(reason)] if reason else None

        return await self.dispatch_bof(
            taskData,
            "outflank_bofs/ask_creds",
            "ask_creds.{arch}.o",
            encoded_args=encoded_args,
            supported_archs=("x64",),
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
