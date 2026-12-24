# Embedding recording

`azure-three.json` and `azure-three.request.json` are the bodies of one real call to `text-embedding-3-large` on Azure OpenAI: three invented sentences, 1024 dimensions, 32 input tokens. The recording contains no headers and no keys.

Tests may remove or damage the `usage` part of a copy to check missing or invalid numbers. The vectors stay as recorded.
