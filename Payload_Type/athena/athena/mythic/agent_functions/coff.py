from mythic_container.MythicCommandBase import *  # import the basics
from mythic_container.MythicRPC import *
from mythic_container.logging import *
from .athena_utils.mythicrpc_utilities import *
from .athena_utils.bof_utilities import *
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.path_utilities import strip_matching_quotes
import base64


def _split_coff_tokens(raw: str) -> list[str]:
    tokens: list[str] = []
    buf: list[str] = []
    quote_char: str | None = None

    for ch in raw:
        if quote_char is not None:
            buf.append(ch)
            if ch == quote_char:
                quote_char = None
            continue
        if ch in ('"', "'"):
            quote_char = ch
            buf.append(ch)
            continue
        if ch.isspace():
            if buf:
                tokens.append("".join(buf))
                buf.clear()
            continue
        buf.append(ch)

    if quote_char is not None:
        raise ValueError("Unclosed quote in COFF arguments.")
    if buf:
        tokens.append("".join(buf))
    return tokens

# create a class that extends TaskArguments class that will supply all the arguments needed for this command
class CoffArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        # this is the part where you'd add in your additional tasking parameters
        self.args = [
            CommandParameter(
                name="coffFile",
                type=ParameterType.File,
                description="Upload COFF file to be executed (typically ends in .o)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default"
                        ),
                        ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Argument String"
                        ),
                    ],
            ),
            CommandParameter(
                name="functionName",
                type=ParameterType.String,
                description="Name of entry function to execute in COFF",
                default_value="go",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Default"
                        ),
                        ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Argument String"
                        ),
                    ],
            ),
            CommandParameter(
                name="arguments",
                type=ParameterType.String,
                description="Arguments converted to bytes using beacon_compatibility.py",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=True,
                        group_name="Argument String"
                        ),
                    ],
            ),
            CommandParameter(
                name="argument_array",
                type=ParameterType.TypedArray,
                choices=["int16", "int32", "string", "wchar", "base64"],
                description="""Arguments to pass to the COFF via the following way:
                -s:123 or int16:123
                -i:123 or int32:123
                -z:hello or string:hello
                -Z:hello or wchar:hello
                -b:SGVsbG9Xb3JsZA== or base64:SGVsbG9Xb3JsZA==""",
                typedarray_parse_function=self.get_arguments,
                default_value=[],
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        group_name="Default"
                        ),
                    ],
            ),
            CommandParameter(
                name="timeout",
                type=ParameterType.Number,
                description="Time to wait for the coff file to execute before killing it (in seconds)",
                default_value=30,
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=False,
                        group_name="Default"
                        ),
                        ParameterGroupInfo(
                        ui_position=3,
                        required=False,
                        group_name="Argument String"
                        ),
                    ],
            ),
            CommandParameter(
                name="async",
                type=ParameterType.Boolean,
                description="Run the COFF asynchronously in the background and stream output until exit or job-kill (auto-enabled when importing BeaconWakeup or BeaconGetStopJobEvent)",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=4,
                        required=False,
                        group_name="Default"
                        ),
                        ParameterGroupInfo(
                        ui_position=4,
                        required=False,
                        group_name="Argument String"
                        ),
                    ],
            ),
        ]

    # you must implement this function so that you can parse out user typed input into your paramters or load your parameters based on some JSON input
    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)

    async def get_arguments(self, arguments: PTRPCTypedArrayParseFunctionMessage) -> PTRPCTypedArrayParseFunctionMessageResponse:
        argument_tokens = []
        for argValue in arguments.InputArray:
            if not argValue:
                continue
            try:
                tokens = _split_coff_tokens(str(argValue))
            except ValueError as exc:
                return PTRPCTypedArrayParseFunctionMessageResponse(
                    Success=False,
                    Error=f"Failed to parse argument '{argValue}': {exc}",
                )
            for token in tokens:
                if token:
                    argument_tokens.append(token)

        coff_arguments = []
        for argument in argument_tokens:
            argument = strip_matching_quotes(argument)
            if ":" not in argument:
                return PTRPCTypedArrayParseFunctionMessageResponse(
                    Success=False,
                    Error=f"Failed to parse argument '{argument}': expected 'type:value' format.",
                )
            argType, value = argument.split(":", 1)
            value = strip_matching_quotes(value)
            if argType in ("int16", "-s"):
                try:
                    coff_arguments.append(["int16", str(int(value))])
                except ValueError:
                    return PTRPCTypedArrayParseFunctionMessageResponse(
                        Success=False,
                        Error=f"Failed to parse argument '{argument}': invalid integer '{value}'.",
                    )
            elif argType in ("int32", "-i"):
                try:
                    coff_arguments.append(["int32", str(int(value))])
                except ValueError:
                    return PTRPCTypedArrayParseFunctionMessageResponse(
                        Success=False,
                        Error=f"Failed to parse argument '{argument}': invalid integer '{value}'.",
                    )
            elif argType in ("string", "-z"):
                coff_arguments.append(["string", value])
            elif argType in ("wchar", "-Z"):
                coff_arguments.append(["wchar", value])
            elif argType in ("base64", "-b"):
                coff_arguments.append(["base64", value])
            else:
                return PTRPCTypedArrayParseFunctionMessageResponse(
                    Success=False,
                    Error=f"Failed to parse argument: {argument}: Unknown value type.",
                )

        return PTRPCTypedArrayParseFunctionMessageResponse(Success=True, TypedArray=coff_arguments)


# this is information about the command itself
class CoffCommand(CommandBase):
    cmd = "coff"
    needs_admin = False
    help_cmd = "coff"
    description = "Execute a COFF file in process. Leverages the Netitude RunOF project. argumentData can be generated using the beacon_generate.py script found in the TrustedSec COFFLoader GitHub repo. This command is not intended to be used directly, but can be."
    version = 1
    author = "@checkymander & @scottctaylor12"
    argument_class = CoffArguments
    attackmapping = ["T1620"]
    browser_script = BrowserScript(script_name="coff", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        parameter_group = taskData.args.get_parameter_group_name()

        is_async = bool(taskData.args.get_arg("async"))
        timeout = taskData.args.get_arg("timeout")
        if is_async:
            if timeout is not None and (isinstance(timeout, bool) or not isinstance(timeout, int) or timeout < 0):
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error="Invalid timeout: expected a non-negative integer number of seconds for async COFF.",
                )
        elif timeout is None or isinstance(timeout, bool) or not isinstance(timeout, int) or timeout <= 0:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="Invalid timeout: expected a positive integer number of seconds.",
            )

        # Retrieve and decode the COFF file
        encoded_file_contents = await get_mythic_file(taskData.args.get_arg("coffFile"))
        decoded_buffer = base64.b64decode(encoded_file_contents)
        original_file_name = await get_mythic_file_name(taskData.args.get_arg("coffFile"))

        # Add arguments for file size and contents
        taskData.args.add_arg(
            "fileSize",
            f"{len(decoded_buffer)}",
            parameter_group_info=[ParameterGroupInfo(group_name=parameter_group, required=True, ui_position=3)],
        )
        taskData.args.add_arg(
            "asm",
            encoded_file_contents,
            parameter_group_info=[ParameterGroupInfo(group_name=parameter_group, required=True, ui_position=3)],
        )

        # Handle argument array if not in "Argument String" group
        if parameter_group != "Argument String":
            taskargs = taskData.args.get_arg("argument_array")
            if not taskargs:
                taskData.args.add_arg(
                    "arguments",
                    "",
                    parameter_group_info=[ParameterGroupInfo(group_name=parameter_group, required=True, ui_position=3)],
                )
            else:
                # Map short-form type codes to full names
                type_aliases = {
                    "s": "int16", "-s": "int16",
                    "i": "int32", "-i": "int32",
                    "z": "string", "-z": "string",
                    "Z": "wchar", "-Z": "wchar",
                    "b": "base64", "-b": "base64",
                }

                # Map argument types to corresponding functions
                arg_generators = {
                    "int16": generate16bitInt,
                    "int32": generate32bitInt,
                    "string": generateString,
                    "wchar": generateWString,
                    "base64": generateBinaryFromBase64,
                }

                # Generate and serialize arguments
                serialized_args = []
                for type_array in taskargs:
                    arg_type, value = type_array
                    arg_type = type_aliases.get(arg_type, arg_type)
                    if arg_type in arg_generators:
                        serialized_args.append(arg_generators[arg_type](value))
                    else:
                        raise ValueError(f"Unsupported COFF argument type: '{arg_type}'")

                encoded_args = base64.b64encode(SerializeArgs(serialized_args)).decode("utf-8")
                taskData.args.add_arg(
                    "arguments",
                    encoded_args,
                    parameter_group_info=[ParameterGroupInfo(group_name=parameter_group, required=True, ui_position=3)],
                )

            # Remove the argument array after processing
            taskData.args.remove_arg("argument_array")

        # Set display parameters
        function_name = taskData.args.get_arg("functionName")
        response.DisplayParams = "-coffFile {} -functionName {} -timeout {} -arguments {}".format(
            original_file_name,
            function_name,
            taskData.args.get_arg("timeout"),
            taskData.args.get_arg("arguments"),
        )
        if is_async:
            response.DisplayParams += " -async true"

        return response
    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
