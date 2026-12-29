# TingNote development

The Windows workflow in `.github/workflows/windows.yml` builds the application and its Native AOT test harness on GitHub Actions. Inspect a run with `gh run view` and use the matching `TingNote-win-x64` artifact for UI checks. Run the extracted application from the directory containing its WinUI DLLs and resources.pri.

The default package is an unpackaged, self-contained x64 application. Keep the model, API credentials and recordings outside the source tree and release archive. Changes to the native sherpa-onnx package require checking the corresponding public c-api.h layout in Core/StreamingAsr.cs. Tests use public model samples and a mock HTTP handler.
