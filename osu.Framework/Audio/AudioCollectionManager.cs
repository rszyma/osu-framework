// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Framework.Audio
{
    /// <summary>
    /// A collection of audio components which need central property control.
    /// </summary>
    public class AudioCollectionManager<T> : AdjustableAudioComponent, IBassAudio
        where T : AudioComponent
    {
        internal List<T> Items = new List<T>();

        // Cached, so that adding and removing items does not allocate.
        private readonly Action<object> addItemAction;
        private readonly Action<object> removeItemAction;

        public AudioCollectionManager()
        {
            addItemAction = i => addItem((T)i);
            removeItemAction = i => removeItem((T)i);
        }

        public void AddItem(T item) => EnqueueAction(addItemAction, item);

        public void RemoveItem(T item) => EnqueueAction(removeItemAction, item);

        private void addItem(T item)
        {
            if (Items.Contains(item)) return;

            // Binding again to the same component does nothing, so items which are added again (such as reused sample channels) stay bound once.
            if (item is AdjustableAudioComponent component)
                component.Adjustments.BindAdjustments(this);
            else if (item is IAdjustableAudioComponent adjustable)
                adjustable.BindAdjustments(this);

            Items.Add(item);
            ItemAdded(item);
        }

        private void removeItem(T item)
        {
            if (!Items.Contains(item)) return;

            if (item is AdjustableAudioComponent component)
                component.Adjustments.UnbindAdjustments(this);
            else if (item is IAdjustableAudioComponent adjustable)
                adjustable.UnbindAdjustments(this);

            Items.Remove(item);
            ItemRemoved(item);
        }

        void IBassAudio.UpdateDevice(int deviceIndex) => UpdateDevice(deviceIndex);

        internal virtual void UpdateDevice(int deviceIndex)
        {
            foreach (var item in Items.OfType<IBassAudio>())
                item.UpdateDevice(deviceIndex);
        }

        protected override void UpdateChildren()
        {
            base.UpdateChildren();

            for (int i = 0; i < Items.Count; i++)
            {
                var item = Items[i];

                if (!item.IsAlive)
                {
                    Items.RemoveAt(i--);
                    ItemRemoved(item);
                    continue;
                }

                item.Update();
            }
        }

        /// <summary>
        /// An item has been added to <see cref="Items"/>.
        /// </summary>
        /// <param name="item">The item which was added.</param>
        protected virtual void ItemAdded(T item)
        {
        }

        /// <summary>
        /// An item has been removed from <see cref="Items"/>. Implementations should dispose the removed item if required.
        /// </summary>
        /// <param name="item">The item which was removed.</param>
        protected virtual void ItemRemoved(T item)
        {
        }

        protected override void Dispose(bool disposing)
        {
            // make the items queue their disposal, so they get disposed when UpdateChildren updates them.
            foreach (var i in Items)
                i.Dispose();

            base.Dispose(disposing);
        }
    }
}
