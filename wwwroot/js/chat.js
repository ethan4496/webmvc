const connection = new signalR.HubConnectionBuilder()
    .withUrl("/chatHub")
    .build();


// Hiển thị cửa sổ chat dạng bong bóng
const chatWindow = document.getElementById("chatWindow");
const chatBubble = document.getElementById("chatBubble");
const chatBubbleHide = document.getElementById("chatBubbleHide");

// Hiện/ẩn bong bóng chat cùng nút x của nó
function setChatBubbleVisible(visible) {
    if (!chatBubble) return;
    chatBubble.style.display = visible ? "block" : "none";
    if (chatBubbleHide) chatBubbleHide.style.display = visible ? "block" : "none";
}

if (chatWindow && chatBubble) {
    const openChatWindow = () => {
        setChatBubbleVisible(false);
        chatWindow.style.display = "block";
        document.getElementById("notificationDot").style.display = "none";
        localStorage.setItem("closeChat", "false");
        sessionStorage.removeItem("hideChatBubble");
    };

    const closeChatWindow = () => {
        chatWindow.style.display = "none";
        setChatBubbleVisible(sessionStorage.getItem("hideChatBubble") !== "true");
        localStorage.setItem("closeChat", "true");
    };

    // Bấm vào bong bóng thì mở cửa sổ chat
    chatBubble.addEventListener("click", openChatWindow);

    // Bấm x thì ẩn bong bóng trong phiên hiện tại (sessionStorage), đóng tab mở lại sẽ hiện lại
    if (chatBubbleHide) {
        chatBubbleHide.addEventListener("click", () => {
            sessionStorage.setItem("hideChatBubble", "true");
            setChatBubbleVisible(false);
        });
    }

    // Đóng cửa sổ chat, quay về bong bóng
    document.getElementById("closeChat").addEventListener("click", function (event) {
        // Kiểm tra xem sự kiện không phải đến từ nút backButton
        if (!event.target.closest("#backButton")) {
            closeChatWindow();
        }
    });

    document.addEventListener("DOMContentLoaded", function () {
        // Mặc định hiển thị bong bóng, trừ khi trước đó người dùng đang mở chat
        const wasOpen = localStorage.getItem("closeChat") === "false";
        if (wasOpen) {
            openChatWindow();
        } else {
            closeChatWindow();
        }
    });
}
// Kết nối SignalR
async function start() {
    try {
        await connection.start();
    } catch (err) {
        console.log(err);
        setTimeout(start, 5000);
    }
};

connection.onclose(async () => {
    await start();
});
// Start the connection.
start();



// Nhận thông báo tin nhắn từ server
connection.on("ReceiveMessageNotification", (receiverId) => {
    const chatWindowEl = document.getElementById("chatWindow");
    // Chỉ chấm đỏ lên bong bóng khi cửa sổ chat đang đóng
    if (chatWindowEl && getComputedStyle(chatWindowEl).display === "none") {
        document.getElementById("notificationDot").style.display = "inline-block";
        // Có tin nhắn mới thì hiện lại bong bóng nếu đang bị ẩn bằng nút x
        sessionStorage.removeItem("hideChatBubble");
        setChatBubbleVisible(true);
    }
});

// Nhận thông báo toast từ server
connection.on("ReceiveToastNotification", (message) => {
    showToast(message, 4, false);
    document.getElementById("notificationBadge").style.display = "inline-block";
});

connection.on("RemoteLogout", function () {
    showToast("Tài khoản đã bị thay đổi, vui lòng đăng nhập lại", 2, false);
    setTimeout(
        function () {
            window.location.href = "/Home/SignOff";
        },
        2000
    );
});
