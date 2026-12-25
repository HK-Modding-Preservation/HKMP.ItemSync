// SPDX-FileCopyrightText: HollowKnight.MultiWorld contributors
// SPDX-License-Identifier: GPL-3.0-only
//
// Adapted from ItemSyncMod/Items/ReceivedItemUIDef.cs:
// https://github.com/Shadudev/HollowKnight.MultiWorld/blob/master/ItemSyncMod/Items/ReceivedItemUIDef.cs
// Adaptation recorded on 2026-12-22 by the HKMP.ItemSync contributors.
// Sender formatting was simplified for HKMP.ItemSync notifications.
// Originally licensed under LGPL 2.1. This copy is distributed under GPLv3
// under the option in section 3 of LGPL 2.1. See LICENSE.txt at the project root.

using ItemChanger;
using ItemChanger.UIDefs;

namespace HkmpItemSync.Sync {

    public class ReceivedItemUIDef : MsgUIDef {
        public static UIDef Convert(UIDef orig, string from, bool includeSender) {
            return orig is MsgUIDef msgDef ? new ReceivedItemUIDef(msgDef, from, includeSender) : orig;
        }

        private ReceivedItemUIDef(MsgUIDef msgUIDef, string from, bool includeSender) {
            From = from;
            IncludeSender = includeSender;

            name = msgUIDef?.name?.Clone();
            shopDesc = msgUIDef?.shopDesc?.Clone();
            sprite = msgUIDef?.sprite?.Clone();
        }

        private string From { get; }
        private bool IncludeSender { get; }

        public override void SendMessage(MessageType type, System.Action callback) {
            var tmp = name;
            if (IncludeSender) name = new BoxedString($"{GetPostviewName()}\nОт игрока {From}");
            try
            {
                base.SendMessage(type, callback);
            }
            finally
            {
                name = tmp;
            }
        }
    }
}
