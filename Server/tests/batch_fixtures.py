"""Legacy batch replies for tests of dispatch, input handling and capacity."""


def successful_batch(commands):
    return {
        "success": True,
        "data": {
            "results": [
                {"tool": command["tool"], "callSucceeded": True, "result": {"success": True}}
                for command in commands
            ]
        },
    }
