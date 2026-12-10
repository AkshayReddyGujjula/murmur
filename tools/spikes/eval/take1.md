# Eval take 1: fast, disfluent, technical English

## Script (read aloud exactly as written)

Okay so, um, I- I- I was looking at the the Murmur repo this morning and, uh, the build was failing on GitHub Actions. [pause] So I opened Claude Code and asked it to, like, check the WASAPI capture code in MicLevelMeter dot cs. It turns out the the the buffer size was wrong, you know, it was set to four thousand and ninety-six instead of, uh, sixteen thousand samples. [pause] Then I- I tried running Parakeet through sherpa-onnx, but no wait, actually it was transcribe dot cpp, with the Vulkan backend on my GTX sixteen sixty Ti. Um, the latency was like three hundred milliseconds, which is- which is pretty good. [pause] Next we need to, uh, deploy the API to Kubernetes, so I'll run kubectl apply, then hook up OAuth with PostgreSQL and, um, Next.js on localhost three thousand. Let's ship it on Tuesday, sorry, Wednesday, and- and- and send the changelog to team at example dot com. [pause] Oh and, uh, remind me to update the PyTorch version in requirements dot txt.

## Verbatim reference (what is spoken; [pause] markers removed)

okay so um i i i was looking at the the murmur repo this morning and uh the build was failing on github actions so i opened claude code and asked it to like check the wasapi capture code in miclevelmeter dot cs it turns out the the the buffer size was wrong you know it was set to four thousand and ninety six instead of uh sixteen thousand samples then i i tried running parakeet through sherpa onnx but no wait actually it was transcribe dot cpp with the vulkan backend on my gtx sixteen sixty ti um the latency was like three hundred milliseconds which is which is pretty good next we need to uh deploy the api to kubernetes so i'll run kubectl apply then hook up oauth with postgresql and um next js on localhost three thousand let's ship it on tuesday sorry wednesday and and and send the changelog to team at example dot com oh and uh remind me to update the pytorch version in requirements dot txt

## Clean reference (the intended dictation)

Okay, so I was looking at the Murmur repo this morning and the build was failing on GitHub Actions. So I opened Claude Code and asked it to check the WASAPI capture code in MicLevelMeter.cs. It turns out the buffer size was wrong; it was set to 4096 instead of 16,000 samples. Then I tried running Parakeet through transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. The latency was 300 milliseconds, which is pretty good. Next we need to deploy the API to Kubernetes, so I'll run kubectl apply, then hook up OAuth with PostgreSQL and Next.js on localhost:3000. Let's ship it on Wednesday and send the changelog to team@example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

## Term checklist (scored separately: exact spelling and casing)

Murmur, GitHub Actions, Claude Code, WASAPI, MicLevelMeter.cs, Parakeet, transcribe.cpp, Vulkan, GTX 1660 Ti, Kubernetes, kubectl, OAuth, PostgreSQL, Next.js, localhost:3000, PyTorch, requirements.txt, 4096, 16,000, 300 milliseconds, Wednesday, team@example.com

## Scoring

1. **Verbatim WER:** the raw model output, normalised (lowercase, punctuation stripped), against the verbatim reference. This shows whether the model hears every word, including stutters.
2. **Clean WER:** the output after the model's clean mode (if any) plus Murmur's TextPipeline, normalised, against the clean reference normalised the same way. This shows final dictation quality.
3. **Term accuracy:** the number of checklist terms reproduced exactly (before vocabulary, and after vocabulary entries are added).
4. **Latency and memory:** time from end of audio to text, load time, peak RAM, on CPU and on Vulkan.
