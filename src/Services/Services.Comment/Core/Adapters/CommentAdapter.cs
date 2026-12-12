// Copyright (c) Richasy. All rights reserved.
// Licensed under the MIT License.

using Bilibili.Main.Community.Reply.V1;
using Richasy.BiliKernel.Adapters;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Comment;
using Richasy.BiliKernel.Models.User;

namespace Richasy.BiliKernel.Services.Comment.Core.Adapters;

internal static class CommentAdapter
{
    public static CommentView ToCommentView(this MainListReply reply, string targetId, CommentTargetType type)
    {
        var upMid = reply.SubjectControl?.UpMid ?? 0;
        var comments = reply.Replies.Select(p => p.ToCommentInformation(targetId, type, upMid)).ToList();
        var top = reply.UpTop ?? reply.VoteTop;
        return new CommentView(comments, targetId, top?.ToCommentInformation(targetId, type, upMid), reply.Cursor.IsEnd, reply.Cursor.Next);
    }

    public static CommentView ToCommentView(this DetailListReply reply, string targetId, CommentTargetType type)
    {
        var root = reply.Root.ToCommentInformation(targetId, type, reply.SubjectControl?.UpMid ?? 0);
        return new CommentView(root.Replies, targetId, root, reply.Cursor.IsEnd, reply.Cursor.Next);
    }

    private static CommentInformation ToCommentInformation(this ReplyInfo info, string targetId, CommentTargetType type, long upMid)
    {
        var id = info.Id.ToString();
        var rootId = info.Root.ToString();
        var isTop = info.ReplyControl?.IsAdminTop == true || info.ReplyControl?.IsUpTop == true;
        var publishTime = DateTimeOffset.FromUnixTimeSeconds(info.Ctime).ToLocalTime();
        var member = info.Member ?? new Member();
        var userProfile = UserAdapterBase.CreateUserProfile(member.Mid > 0 ? member.Mid : info.Mid, member.Name, member.Face, 96d);
        var profileDetail = new UserDetailProfile(userProfile, default, Convert.ToInt32(member.Level), member.VipType > 0, member.IsSeniorMember > 0);
        var communityInfo = new CommentCommunityInformation(id, info.Like, Convert.ToInt32(info.Count), info.ReplyControl?.Action == 1);
        var content = (info.Content ?? new Bilibili.Main.Community.Reply.V1.Content()).ToEmoteText();
        return new CommentInformation(id, content, rootId, isTop, profileDetail, publishTime, communityInfo)
        {
            CommentId = targetId,
            CommentType = type,
            ParentId = info.Parent.ToString(),
            UpMid = upMid,
            Replies = info.Replies.Select(r => r.ToCommentInformation(targetId, type, upMid)).ToList(),
        };
    }
}
