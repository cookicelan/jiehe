"""Optional instrumentation; normal training keeps its existing augmentation."""
import hashlib
import json
import multiprocessing
import os
import time
from pathlib import Path
import numpy as np
import torch
from .dataloader import DetrDataset
from .utils_fit import fit_one_epoch


def loader_options(num_workers, persistent_workers, prefetch_factor):
    if num_workers < 0 or prefetch_factor < 1:
        raise ValueError('num_workers must be >= 0; prefetch_factor must be >= 1')
    if num_workers == 0:
        return {}
    return dict(persistent_workers=bool(persistent_workers), prefetch_factor=int(prefetch_factor))


class BenchmarkDataset(DetrDataset):
    """Identical per-sample augmentations across worker-reuse A/B runs.

    Shared epoch state is required: changing a normal parent attribute would not
    reach persistent worker copies. Each epoch still has new augmentations.
    """
    def __init__(self, *args, seed=20260922, **kwargs):
        super().__init__(*args, **kwargs)
        self.seed = seed
        self.epoch_state = multiprocessing.Value('i', 0)

    def set_epoch(self, epoch):
        self.epoch_state.value = epoch

    def __getitem__(self, index):
        old = np.random.get_state()
        np.random.seed((self.seed + self.epoch_state.value * 1000003 + index) % 2**32)
        try:
            return super().__getitem__(index)
        finally:
            np.random.set_state(old)


def sync():
    if torch.cuda.is_available():
        torch.cuda.synchronize()


class TimedLoader:
    def __init__(self, loader, name, metrics):
        self.loader, self.name, self.metrics = loader, name, metrics

    def __iter__(self):
        sync()
        started = time.perf_counter()
        iterator = iter(self.loader)
        pids = [w.pid for w in getattr(iterator, '_workers', [])]
        count = 0
        first_done = None
        signature = hashlib.sha256()
        for batch in iterator:
            if count and first_done is None:
                sync()
                first_done = time.perf_counter() - started
            if not count:
                self.metrics[self.name + '_first_batch_ready_s'] = time.perf_counter() - started
            signature.update(batch[0].numpy().tobytes())
            for target in batch[1]:
                signature.update(target['boxes'].numpy().tobytes())
                signature.update(target['labels'].numpy().tobytes())
            count += len(batch[0])
            yield batch
        sync()
        self.metrics.update({self.name + '_seconds': time.perf_counter() - started,
                             self.name + '_images': count,
                             self.name + '_worker_pids': pids,
                             self.name + '_input_sha256': signature.hexdigest(),
                             self.name + '_first_batch_done_s': first_done or time.perf_counter() - started})


class TimedEvaluation:
    def __init__(self, callback, metrics):
        self.callback, self.metrics = callback, metrics

    def on_epoch_end(self, *args):
        sync(); started = time.perf_counter()
        self.callback.on_epoch_end(*args)
        sync(); self.metrics['evaluation_seconds'] = time.perf_counter() - started


def timed_epoch(model_train, model, detr_loss, loss_history, eval_callback, optimizer, epoch,
                epoch_step, epoch_step_val, gen, gen_val, Epoch, cuda, fp16, scaler,
                save_period, save_dir, local_rank=0):
    metrics = dict(epoch=epoch + 1, batch_size=gen.batch_size,
                   persistent_workers=gen.persistent_workers, fp16=fp16,
                   learning_rates=[g['lr'] for g in optimizer.param_groups])
    if cuda: torch.cuda.reset_peak_memory_stats()
    sync(); started = time.perf_counter()
    fit_one_epoch(model_train, model, detr_loss, loss_history, TimedEvaluation(eval_callback, metrics),
                  optimizer, epoch, epoch_step, epoch_step_val,
                  TimedLoader(gen, 'train', metrics), TimedLoader(gen_val, 'val', metrics),
                  Epoch, cuda, fp16, scaler, save_period, save_dir, local_rank)
    sync()
    metrics['epoch_seconds'] = time.perf_counter() - started
    metrics['train_loss'] = loss_history.losses[-1]
    metrics['val_loss'] = loss_history.val_loss[-1]
    metrics['map'] = eval_callback.maps[-1]
    if cuda:
        metrics['peak_allocated_gib'] = torch.cuda.max_memory_allocated() / 2**30
        metrics['peak_reserved_gib'] = torch.cuda.max_memory_reserved() / 2**30
    if not np.isfinite([metrics['train_loss'], metrics['val_loss']]).all():
        raise RuntimeError('Non-finite training/validation loss')
    with (Path(save_dir) / 'benchmark_metrics.jsonl').open('a', encoding='utf-8') as f:
        f.write(json.dumps(metrics, ensure_ascii=False) + '\n')
    print('BENCHMARK_EPOCH ' + json.dumps(metrics), flush=True)
