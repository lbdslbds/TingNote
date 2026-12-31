# Third-party components

- [Windows App SDK and WinUI](https://github.com/microsoft/WindowsAppSDK) — Microsoft, distributed under the applicable Windows App SDK runtime terms.
- [.NET](https://github.com/dotnet/runtime) — .NET Foundation and contributors, MIT.
- [NAudio](https://github.com/naudio/NAudio) — Mark Heath and contributors, MIT.
- [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) — sherpa-onnx contributors, Apache-2.0.
- [ONNX Runtime](https://github.com/microsoft/onnxruntime) — Microsoft and contributors, MIT. Supplied by the sherpa-onnx native runtime package.
- [Intel Distribution of OpenVINO](https://github.com/openvinotoolkit/openvino) — Windows runtime and Intel NPU, GPU and CPU plugins supplied by OpenVINO.runtime.win 2026.5.1. See the included Intel license, redistribution terms and third-party notices in `notices/OpenVINO`.
- [OnnxSharp](https://github.com/nietras/OnnxSharp) — nietras, MIT. Used to specialize X-ASR and construct the RE-USE inference graphs.
- [Google.Protobuf](https://github.com/protocolbuffers/protobuf) — Google, BSD-3-Clause.
- [X-ASR](https://github.com/Gilgamesh-J/X-ASR) — optional speech model downloaded separately from the [sherpa-onnx release](https://k2-fsa.github.io/sherpa/onnx/x-asr/index.html). No model weights are included in the portable application.
- [Horizon Labs multilingual-zeroshot-small](https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small/tree/414e20d3dcea7913b217342cb7913bfde65a6537) — optional, separately installed local classifier and tokenizer. Copyright 2026 Horizon Labs, Apache-2.0. Derived from mmBERT-small (MIT). See the upstream [license](https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small/blob/414e20d3dcea7913b217342cb7913bfde65a6537/LICENSE) and [notice](https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small/blob/414e20d3dcea7913b217342cb7913bfde65a6537/NOTICE).

- [NVIDIA NemotronLabs RE-USE](https://huggingface.co/nvidia/NVIDIA-NemotronLabs-RE-USE/tree/31f82f2efad1095034492f236e8dac9239ba713b) — optional speech enhancement model. Copyright 2026 NVIDIA CORPORATION & AFFILIATES. [OpenMDW-1.1](https://huggingface.co/nvidia/NVIDIA-NemotronLabs-RE-USE/blob/31f82f2efad1095034492f236e8dac9239ba713b/LICENSE). TingNote implements the inference pipeline locally using OpenVINO, an optional system OpenCL runtime and a CPU implementation of the [Mamba selective scan](https://github.com/state-spaces/mamba). Weights and compiled models are installed separately.

DeepSeek is an optional hosted service. The configured service's terms apply to requests.
