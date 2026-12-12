* 修复了使用 Gemini OpenAI 兼容接口配置思考强度时，同时发送 `reasoning_effort` 与 `thinking_config` 导致请求报错的问题，现已自动将思考强度映射至 `thinking_level`。
* 修复了在 Gemini 3/4 系列模型下进行工具调用时，因缺少或丢失 `thought_signature` 导致请求报错的问题，完整保留并回放模型返回的工具调用签名，同时兼容系统自动注入的上下文工具调用。
