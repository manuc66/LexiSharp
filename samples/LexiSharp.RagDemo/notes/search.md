---
title: How BM25 ranks documents
category: search
tags: [bm25, ranking]
---
BM25 ranks documents by term frequency and inverse document frequency. Long documents are penalized through length normalization. Rare terms weigh more than common ones in every score. Field-weighted variants score titles above body text. Tuning k1 and b on labelled queries beats guessing them.
