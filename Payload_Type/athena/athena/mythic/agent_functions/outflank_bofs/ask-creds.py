import json

from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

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
        raw = (self.command_line or "").strip()
        if not raw:
            return
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(parsed)
            return
        lowered = raw.lower()
        for prefix in ("--reason", "-reason"):
            if lowered == prefix or (
                lowered.startswith(prefix) and raw[len(prefix)] in (" ", "\t", "=")
            ):
                parse_cli_arguments(self, ("reason",), require_args=False)
                return
        if len(raw) >= 2 and raw[0] == raw[-1] and raw[0] in ("'", '"') and raw[0] not in raw[1:-1]:
            self.add_arg("reason", raw[1:-1])
            return
        self.add_arg("reason", raw)

    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)



    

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
